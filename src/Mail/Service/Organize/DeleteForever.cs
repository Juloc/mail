using Base.Core;
using Base.Service;

namespace Mail.Organize;

/// <summary>
/// Deletes mails of the trash for good (F2). Dangerous and without Undo (DECISIONS 3): the tool door runs it only with the hub's statement that the person approved exactly these arguments, and the service
/// itself refuses mail that is not in the trash folder of the account. Behind <see cref="OrganizeSwitches"/>. The mails are found by their mail id before they are deleted; one that cannot be identified stops the whole call, one that is not in the trash any more is counted as such.
/// </summary>
[Tool]
public sealed class DeleteForever(IServiceProvider services, OrganizeSwitches switches) : Service<MailSelection, DeletedMails>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, NoUndo = true, Preview = typeof(PreviewDeleteForever), GoesOut = false, ForeignText = true };

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override async ValueTask<Result<DeletedMails>> Run(Call<MailSelection> c)
    {
        if (!switches.DeleteForever) return Organizer.DeleteOff;
        var prepared = await Organizer.PrepareAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        if (p.Role != "trash")
        {
            try { return await p.ServerAsync(c.Ct) is { } server && await Organizer.FolderOfRoleAsync(server, "trash", c.Ct) is null ? Organizer.NoTrash : Organizer.NotInTrash; }
            catch (Data.Mailbox.MailServerException) { return Organizer.ServerFailed; }
        }
        var done = await Organizer.DeleteAsync(services, c.Tx, p, c.Ct);
        if (done.Ok) c.Changed("delete", "mail", c.In.Account.ToString("D"), null, null);            // the account only: no mail is named in the AI's history (TOOL-05)
        return done;
    }
}

/// <summary>Takes back what an organizing step did: moved mails go back to their folder with their labels, read and star go back to what they were. Takes the id the step answered; works once (again only when the answer says the mailbox stopped answering).</summary>
[Tool]
public sealed class UndoOrganize(IServiceProvider services) : Service<Guid, Undone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<Undone>> Run(Call<Guid> c)
    {
        var done = await Organizer.UndoAsync(services, c.Tx, c.UserId, c.In, c.Ct);
        if (done.Ok) c.Changed("undo", "mail", c.In.ToString("D"), null, null);
        return done;
    }
}

/// <summary>The rows a list posted; <paramref name="Threads"/>: each row stands for its conversation in that folder.</summary>
public sealed record RowChoice(IReadOnlyList<Guid> Rows, bool Threads = false);

/// <summary>The mails behind chosen rows, and how many of the rows are not there any more.</summary>
public sealed record ResolvedRows(IReadOnlyList<RowRef> Mails, int Gone);

/// <summary>
/// The addresses of rows of a list, by the ids the page wrote (a selection, a row's menu). Only the caller's own rows; ids that are not theirs are left out. A row of a conversation stands for the mails of its account,
/// folder and thread that are not newer than the row itself: what arrived after the page was loaded was never seen and stays.
/// </summary>
[NoTool("the lists' own helper")]
public sealed class ResolveRows : Service<RowChoice, ResolvedRows>
{
    public const int MaxMails = 2000;

    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(RowChoice input) => input.Rows.Count is 0 or > MailSelection.MaxMails ? Error.Invalid("organize.rows", "Choose between 1 and 100 mails.") : null;

    protected override async ValueTask<Result<ResolvedRows>> Run(Call<RowChoice> c)
    {
        var ids = c.In.Rows.ToArray();
        var found = await c.Sql.QueryAsync("""
            with chosen as (select account_id, folder_id, thread_id, row_id, coalesce(arrived, date) as at, uid from mail_header where owner_id = $1 and row_id = any($2))
            select x.account_id, x.folder_id, x.gmail_id, x.row_id from (
              select h.account_id, h.folder_id, h.gmail_id, h.row_id, h.uid from chosen c join mail_header h on h.owner_id = $1 and h.row_id = c.row_id
              union
              select h.account_id, h.folder_id, h.gmail_id, h.row_id, h.uid from chosen c
                join mail_header h on h.owner_id = $1 and h.account_id = c.account_id and h.folder_id = c.folder_id and h.thread_id = c.thread_id and h.thread_id <> ''
                  and (coalesce(h.arrived, h.date), h.uid) <= (c.at, c.uid)
              where $3
            ) x order by x.account_id, x.folder_id, x.uid limit $4
            """, static r => new RowRef(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3)), c.Ct, c.UserId, ids, c.In.Threads, MaxMails + 1);
        if (found.Count > MaxMails) return Error.Invalid("organize.too_many", "These conversations hold more than 2000 mails. Choose fewer.");
        var here = found.Select(r => r.Row).ToHashSet();
        return new ResolvedRows(found, ids.Count(id => !here.Contains(id)));
    }
}

/// <summary>Makes one "Rückgängig" record of the records that one step on many mails left (a hundred mails a call), so the link of the hint stays short and takes all of them back. Only the caller's own records.</summary>
[NoTool("the pages' own helper")]
public sealed class JoinUndos : Service<IReadOnlyList<Guid>, IReadOnlyList<Guid>>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<IReadOnlyList<Guid>>> Run(Call<IReadOnlyList<Guid>> c) => (await Organizer.JoinUndoAsync(c.Tx, c.UserId, c.In, c.Ct)).ToList();
}
