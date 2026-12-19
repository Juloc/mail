using System.Globalization;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;
using Npgsql;

namespace Mail.Tasks;

/// <param name="Folder">The folder's id of the mail, as list_mail or search_mail gives it.</param>
/// <param name="Uid">The mail's UID in that folder.</param>
/// <param name="Account">The account's address or id, as list_mail gives it. Needed when the person has several accounts.</param>
/// <param name="Title">The task's title; the mail's subject when left out.</param>
/// <param name="DueOn">The day it is due, as yyyy-MM-dd; none when left out.</param>
/// <param name="Note">A note for the task; the sender and the date of the mail when left out. The text of the mail is never sent.</param>
public sealed record MakeTaskInput(string Folder, uint Uid, string? Account = null, string? Title = null, string? DueOn = null, string? Note = null);

/// <param name="Created">False when To-Do already had a task for this mail (nothing was made twice).</param>
public sealed record MadeTask(bool Created, string? TodoId);

/// <summary>
/// Makes a To-Do task from a mail, through To-Do's own door (DECISIONS 28): the mail is found in Mail's cache (live only when it is not cached), the task is sent with the mail's id as its ref, so a repeat makes no second task. Only the
/// subject, the sender and the date leave Mail, never the text of the mail.
/// </summary>
[Tool(Main = true)]
public sealed class MakeTask(IServiceProvider services, NpgsqlDataSource db, HubPeople people, TodoLink link, TodoDoor door) : Service<MakeTaskInput, MadeTask>
{
    public const int MaxTitle = 200, MaxRef = 100, MaxNote = 2000;

    // Execute: the call to another server (To-Do) must not sit inside an open transaction; the one read is the person's own cache rows (SVC-01).
    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    public static Error NoTodo => Error.Conflict("mail.task_no_todo", "To-Do is not connected. An administrator connects To-Do in Settings > Connections with the right \"deliver\".");
    public static Error NoHub => Error.Conflict("mail.task_no_hub", "To-Do does not know this person: they must sign in through the hub (the same sign-in as To-Do).");
    public static Error Failed => new(ErrorKind.BadGateway, "mail.task_failed", "To-Do did not take the task. Try again later.");

    protected override Error? Validate(MakeTaskInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        if (input.Uid == 0) v.Fail("uid", Validator.Required);
        v.OptionalText("account", input.Account, 200);
        v.OptionalText("title", input.Title, MaxTitle);
        v.OptionalText("note", input.Note, MaxNote, multiline: true);
        if (!string.IsNullOrWhiteSpace(input.DueOn) && !DateOnly.TryParseExact(input.DueOn.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) v.Fail("dueOn", Validator.NotValid);
        return v.Error;
    }

    // Mail's own copy of the header (DATA-01: the owner and one of the person's accounts). $1 owner, $2 accounts, $3 folder, $4 uid.
    private const string CachedSql = "select account_id, gmail_id, from_text, subject, date from mail_header where owner_id = $1 and account_id = any($2) and folder_id = $3 and uid = $4";

    protected override async ValueTask<Result<MadeTask>> Run(Call<MakeTaskInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        var folder = c.In.Folder.Trim();
        var found = await db.QueryAsync(CachedSql, static r => (Account: r.GetGuid(0), Gmail: r.GetString(1), From: r.GetString(2), Subject: r.GetString(3), Date: r.GetFieldValue<DateTimeOffset>(4)), c.Ct,
            c.UserId, accounts.Value.Select(a => a.Id).ToArray(), folder, (long)c.In.Uid);
        if (found.Count > 1) return MailAccess.AccountNeeded(accounts.Value);
        (Guid Account, string Gmail, string From, string Subject, DateTimeOffset Date) mail;
        if (found.Count == 1) mail = found[0];
        else
        {
            var one = accounts.Value.Count == 1 ? accounts.Value[0] : null;
            if (one is null) return MailAccess.AccountNeeded(accounts.Value);
            var live = await MailAccess.LiveAsync<MailHeader>(async ct =>
            {
                var server = await MailAccess.OpenAsync(services, c.UserId, one.Id, ct);
                if (server is null) return MailAccess.NotConnected;
                await using (server) return await MailAccess.FindAsync(server, folder, c.In.Uid, ct) is { } h ? h : Error.NotFound("mail.not_found", "No such mail.");
            }, c.Ct);
            if (!live.Ok) return live.Error!;
            var h = live.Value;
            mail = (one.Id, h.GmailId, h.From, h.Subject, h.Date);
        }

        if (await people.SubOfAsync(c.UserId, c.Ct) is not { } sub) return NoHub;
        if (await link.FindAsync(c.Ct) is not { } connection) return NoTodo;

        var title = Cut(string.IsNullOrWhiteSpace(c.In.Title) ? (mail.Subject.Trim().Length == 0 ? mail.From : mail.Subject.Trim()) : c.In.Title.Trim(), MaxTitle);
        var note = string.IsNullOrWhiteSpace(c.In.Note) ? Cut($"{mail.From}, {mail.Date.UtcDateTime:yyyy-MM-dd HH:mm} UTC", MaxNote) : c.In.Note.Trim();
        var reference = Cut(mail.Gmail.Length > 0 ? "mail:" + mail.Gmail : $"mail:{mail.Account:N}:{folder}:{c.In.Uid}", MaxRef);
        var sent = await door.SendAsync(connection, new TodoTask(sub, reference, title, string.IsNullOrWhiteSpace(c.In.DueOn) ? null : c.In.DueOn.Trim(), note), c.Ct);
        return sent.Status switch
        {
            TodoSend.Created => new MadeTask(true, sent.Id),
            TodoSend.Existing => new MadeTask(false, sent.Id),
            TodoSend.NoPerson => NoHub,                      // To-Do does not know this sub
            _ => Failed,
        };
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
