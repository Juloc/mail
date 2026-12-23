using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Compose;

// The writing window: the one mail the person is writing, kept in Mail while they move through the app. Every step names the owner; nothing leaves but through the outbox (QueueSend's way, DECISIONS 38).

internal static class WritingErrors
{
    public static Error Gone => Error.NotFound("mail.writing_gone", "This mail is not open any more.");
    public static Error NotKept => Error.Conflict("mail.writing_not_kept", "The mail that is open could not be put into the drafts.");
}

/// <summary>What the window shows (one call, for every page): the fields and the person's accounts; <see cref="WritingView.None"/> when nothing is being written.</summary>
[NoTool("the person's own writing window")]
public sealed class ReadWriting : Service<None, WritingView>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override async ValueTask<Result<WritingView>> Run(Call<None> c)
    {
        var batch = c.Sql.Batch();
        var rows = batch.Add("""
            select w.id, w.mode, w.account_id, w.to_text, w.cc_text, w.bcc_text, w.subject, w.body, w.problem, w.left_out,
                   array(select m->>'Name' from jsonb_array_elements(w.meta) with ordinality as x(m, i) order by i),
                   array(select length(f)::bigint from unnest(w.files) with ordinality as y(f, i) order by i),
                   w.start_hash, w.origin
            from mail_writing w where w.owner_id = $1
            """, static r => (Key: r.GetGuid(0), Mode: r.GetString(1), Account: r.IsDBNull(2) ? (Guid?)null : r.GetGuid(2), To: r.GetString(3), Cc: r.GetString(4), Bcc: r.GetString(5), Subject: r.GetString(6), Text: r.GetString(7),
                Problem: r.IsDBNull(8) ? null : r.GetString(8), LeftOut: r.GetInt32(9), Names: r.GetFieldValue<string[]>(10), Sizes: r.GetFieldValue<long[]>(11)), c.UserId);
        var accounts = batch.Add("select id, case when name = '' then address else name || ' · ' || address end from mail_account where owner_id = $1 order by lower(name), lower(address), id", static r => new FromChoice(r.GetGuid(0), r.GetString(1)), c.UserId);
        await batch.RunAsync(c.Ct);
        if (rows.Items.Count == 0) return WritingView.None;
        var row = rows.Items[0];
        return new WritingView(row.Key, row.Mode, row.Account, row.To, row.Cc, row.Bcc, row.Subject, row.Text, [.. row.Names.Zip(row.Sizes, (n, s) => new WritingFile(n, s))], row.Problem, row.LeftOut, false, accounts.Items);
    }
}

/// <summary>
/// "Neue Mail", "Antworten", "Weiterleiten", a draft: the window gets that mail. A window with something typed in it goes into the drafts first (the caller says so); when the mailbox does not take it, nothing changes and the
/// first stays. The same link again keeps the window as it is.
/// </summary>
[NoTool("the person's own writing window")]
public sealed class StartWriting(NpgsqlDataSource db, IServiceProvider services, WritingOwners owners) : Service<StartRequest, WritingStarted>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    protected override async ValueTask<Result<WritingStarted>> Run(Call<StartRequest> c)
    {
        var current = await Writing.ReadAsync(db, c.UserId, c.Ct);
        if (current is not null && c.In.Compose.Mode != ComposeRequest.New && current.Origin == c.In.Origin) return new WritingStarted(false);

        var draft = await Drafting.ReadAsync(services, c.UserId, c.In.Compose with { WithFiles = true }, c.Ct);
        if (!draft.Ok) return draft.Error!;
        var kept = false;
        if (current is { Changed: true })
        {
            var saved = await KeepInDrafts.RunAsync(services, db, c.UserId, current, c.Ct);
            if (!saved.Ok) return WritingErrors.NotKept;
            kept = true;
        }

        var d = draft.Value;
        var next = new Writing(Ids.New(), c.In.Origin, c.In.Compose.Mode, d.AccountId, string.Join(", ", d.To), string.Join(", ", d.Cc), string.Join(", ", d.Bcc), d.Subject, Writing.Plain(d.Text), d.InReplyTo,
            d.Files, d.DraftId, null, d.LeftOut, "") { References = d.References };
        await (next with { StartHash = next.Hash() }).SaveAsync(db, c.UserId, c.Ct);
        owners.Add(c.UserId);
        return new WritingStarted(kept);
    }
}

/// <summary>A window's mail into the drafts of its account; the draft it was opened from goes to the trash once the new one is there.</summary>
internal static class KeepInDrafts
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    public static async ValueTask<Result<None>> RunAsync(IServiceProvider services, NpgsqlDataSource db, Guid owner, Writing writing, CancellationToken ct)
    {
        var mail = writing.ToInput();
        if (ComposeChecks.Check(mail, requireTo: false).Error is { } wrong) return wrong;
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), owner, writing.AccountId, ct);
        if (!from.Ok) return from.Error!;
        var saved = await Drafts.SaveAsync(services, owner, from.Value.Id, mail.ToMail(), ct, Limit);
        if (!saved.Ok) return saved.Error!;
        if (writing.DraftId.Length > 0) await OldDrafts.TrashAsync(services, db, owner, new OldDraft(from.Value.Id, writing.DraftId), ct);
        return new None();
    }
}

/// <summary>
/// The draft a window was opened from, once it is saved again, sent or thrown away: into the trash (it can be taken back), by its lasting id. A mailbox that does not answer leaves it where it is, and says nothing:
/// the person's mail is safe either way.
/// </summary>
internal static class OldDrafts
{
    public static async ValueTask TrashAsync(IServiceProvider services, NpgsqlDataSource db, Guid owner, OldDraft draft, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            await using var server = await Mail.Tools.MailAccess.OpenAsync(services, owner, draft.Account, limit.Token);
            if (server is null) return;
            var roles = await server.RolesAsync(limit.Token);
            var drafts = roles.FirstOrDefault(r => r.Value == "drafts").Key;
            var trash = roles.FirstOrDefault(r => r.Value == "trash").Key;
            if (drafts is null || trash is null) return;
            if (!(await server.FindAsync(drafts, [draft.Id], limit.Token)).TryGetValue(draft.Id, out var uid)) return;
            await server.MoveAsync(drafts, [uid], trash, limit.Token);
            await db.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and gmail_id = $4", limit.Token, owner, draft.Account, drafts, draft.Id);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            (services.GetService<ILogger<StartWriting>>())?.LogInformation("The old draft of account {Account} stays: {Kind}", draft.Account, e is MailServerException m ? m.Code : e.GetType().Name);
        }
    }
}

/// <summary>What the person typed goes into the window's row ("Gespeichert"). A window of another key (an old tab) is "gone" and writes nothing.</summary>
[NoTool("the person's own writing window")]
public sealed class SaveWriting : Service<WritingEdit, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(WritingEdit e)
    {
        var v = new Validator();
        if (e.Text.Length > ComposeChecks.MaxText) v.Fail("text", Validator.NotValid);
        if (e.Subject.Length > 300 || e.To.Length > 8000 || e.Cc.Length > 8000 || e.Bcc.Length > 8000) v.Fail("subject", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<WritingEdit> c)
    {
        var w = await Writing.LockAsync(c.Tx, c.UserId, c.Ct);
        if (w is null || w.Key != c.In.Key) return WritingErrors.Gone;
        var e = c.In;
        List<OutgoingFile> files = [.. w.Files.Where(f => !e.Removed.Contains(WritingFile.KeyOf(f.Name, f.Data.Length)))];
        files.AddRange(e.NewFiles);
        if (files.Count > ComposeChecks.MaxFiles || files.Sum(f => (long)f.Data.Length) > ComposeChecks.MaxFileBytes) return Error.Invalid("mail.files_invalid", "Too many or too large files.");
        if (files.Any(f => ComposeChecks.HasControl(f.Name) || ComposeChecks.HasControl(f.ContentType) || f.Name.Length is 0 or > 200)) return Error.Invalid("mail.files_invalid", "A file cannot be attached.");
        await (w with { AccountId = e.AccountId ?? w.AccountId, To = e.To, Cc = e.Cc, Bcc = e.Bcc, Subject = e.Subject, Text = Writing.Plain(e.Text), Files = files, Problem = null }).SaveAsync(c.Tx, c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>Notes on the window why a step did not work, so the window says it.</summary>
[NoTool("the person's own writing window")]
public sealed class NoteWriting : Service<(Guid Key, string Problem), None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<(Guid Key, string Problem)> c)
    {
        await c.Tx.ExecAsync("update mail_writing set problem = $3 where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In.Key, c.In.Problem);
        return new None();
    }
}

/// <summary>
/// "Schließen": the window goes away and what was written stays as a draft in the mailbox. An untouched window leaves nothing behind. When the mailbox does not take the draft, the window stays. Returns whether a draft was saved.
/// </summary>
[NoTool("the person's own writing window")]
public sealed class CloseWriting(NpgsqlDataSource db, IServiceProvider services) : Service<Guid, bool>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    protected override async ValueTask<Result<bool>> Run(Call<Guid> c)
    {
        var w = await Writing.ReadAsync(db, c.UserId, c.Ct);
        if (w is null || w.Key != c.In) return false;
        if (w.Changed)
        {
            var saved = await KeepInDrafts.RunAsync(services, db, c.UserId, w, c.Ct);
            if (!saved.Ok) return saved.Error!;
        }
        await db.ExecAsync("delete from mail_writing where owner_id = $1 and id = $2", CancellationToken.None, c.UserId, c.In);
        return w.Changed;
    }
}

/// <summary>"Senden" of the window: the mail goes into the outbox (it leaves after ten seconds, as always) and the window's row goes, in one transaction. The window's key is the outbox row's id, so two clicks are one mail.</summary>
[NoTool("the person's own writing window")]
public sealed class SendWriting(TimeProvider clock, IServiceProvider services) : Service<Guid, WritingSent>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<WritingSent>> Run(Call<Guid> c)
    {
        var w = await Writing.LockAsync(c.Tx, c.UserId, c.Ct);
        if (w is null || w.Key != c.In) return WritingErrors.Gone;
        var mail = w.ToInput();
        if (ComposeChecks.Check(mail, requireTo: true).Error is { } wrong) return wrong;
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), c.UserId, w.AccountId, c.Ct);
        if (!from.Ok) return from.Error!;
        var id = await OutboxStore.AddAsync(c.Tx, c.UserId, from.Value.Id, mail.ToMail() with { WrittenAs = w.Mode }, clock.GetUtcNow().Add(OutboxWorker.Delay), c.Ct, w.Key);
        await c.Tx.ExecAsync("delete from mail_writing where owner_id = $1", c.Ct, c.UserId);
        return new WritingSent(id, w.DraftId.Length > 0 ? new OldDraft(from.Value.Id, w.DraftId) : null);
    }
}

/// <summary>The draft a sent or thrown-away mail came from goes to the trash.</summary>
[NoTool("the person's own writing window")]
public sealed class TrashOldDraft(NpgsqlDataSource db, IServiceProvider services) : Service<OldDraft, None>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<OldDraft> c)
    {
        await OldDrafts.TrashAsync(services, db, c.UserId, c.In, c.Ct);
        return new None();
    }
}

/// <summary>"Verwerfen": the window's row goes. Returns the draft it was opened from, which the caller then puts into the trash.</summary>
[NoTool("the person's own writing window")]
public sealed class DiscardWriting : Service<Guid, OldDraft?>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<OldDraft?>> Run(Call<Guid> c)
    {
        var w = await Writing.LockAsync(c.Tx, c.UserId, c.Ct);
        if (w is null || w.Key != c.In) return WritingErrors.Gone;
        await c.Tx.ExecAsync("delete from mail_writing where owner_id = $1", c.Ct, c.UserId);
        OldDraft? old = w.DraftId.Length > 0 && w.AccountId is { } account ? new OldDraft(account, w.DraftId) : null;
        return old;
    }
}

/// <summary>Whether anything was typed in the window of this key (asked before "Verwerfen").</summary>
[NoTool("the person's own writing window")]
public sealed class WritingChanged(NpgsqlDataSource db) : Service<Guid, bool>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write") { ReadsOnly = true };

    protected override async ValueTask<Result<bool>> Run(Call<Guid> c) => await Writing.ReadAsync(db, c.UserId, c.Ct) is { } w && w.Key == c.In && w.Changed;
}

/// <summary>
/// "Rückgängig" after "Senden" from the window: the waiting mail is taken out of the outbox, as <see cref="UndoSend"/> does, and comes back into the window, so nothing typed is lost. A window that is open with another mail
/// keeps its place; then the taken-back mail is gone, as with the plain Undo. True when the window has it again.
/// </summary>
[NoTool("the person's own writing window")]
public sealed class TakeBackSend(TimeProvider clock, WritingOwners owners) : Service<Guid, bool>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<bool>> Run(Call<Guid> c)
    {
        var rows = await c.Tx.QueryAsync("delete from mail_outbox where id = $1 and owner_id = $2 and state = 'waiting' and attempts = 0 and due_at > $3 returning payload::text, files, account_id",
            static r => (Json: r.GetString(0), Files: r.GetFieldValue<byte[][]>(1), Account: r.IsDBNull(2) ? (Guid?)null : r.GetGuid(2)), c.Ct, c.In, c.UserId, clock.GetUtcNow());
        if (rows.Count == 0) return Error.NotFound("mail.undo_gone", "The mail has already left or is not yours.");
        if (await Writing.LockAsync(c.Tx, c.UserId, c.Ct) is not null) return false;
        var mail = OutboxPayload.Unpack(rows[0].Json, rows[0].Files);
        // no start of its own: everything in it counts as typed
        await new Writing(Ids.New(), "", // an answer or a forward is called so again
            mail.WrittenAs is ComposeRequest.Reply or ComposeRequest.ReplyAll or ComposeRequest.Forward ? mail.WrittenAs : mail.InReplyTo is null ? ComposeRequest.New : ComposeRequest.Reply, rows[0].Account, string.Join(", ", mail.To), string.Join(", ", mail.Cc), string.Join(", ", mail.Bcc), mail.Subject, mail.Text, mail.InReplyTo,
            mail.Files, "", null, 0, "") { References = mail.References ?? [] }.SaveAsync(c.Tx, c.UserId, c.Ct);
        owners.Add(c.UserId);
        return true;
    }
}

/// <summary>
/// The people of the person's own mail whose address or name holds what was typed: those who wrote and those sent mail went to, most often first, at most 8. The own addresses are left out. Only the caller's copy is asked.
/// </summary>
[NoTool("the suggestions of the person's address field")]
public sealed class SuggestPeople : Service<string, PersonHint[]>
{
    public const int Most = 8;

    public override ServiceInfo Info => new(Op.Read, "mail.write");

    // $1 owner, $2 the words as a pattern. A sender stands as "Name <address>", a recipient the same way, one a line.
    private const string Sql = """
        with seen as (
          select h.from_text as who, coalesce(h.arrived, h.date) as at from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          where h.owner_id = $1 and s.role not in ('junk', 'trash', 'drafts') and h.from_text ilike $2
          union all
          select w.who, coalesce(h.arrived, h.date) from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
            cross join lateral unnest(string_to_array(h.to_text, E'\n')) as w(who)
          where h.owner_id = $1 and s.role = 'sent' and h.to_text ilike $2 and w.who ilike $2
        ),
        one as (
          select lower(case when position('<' in who) > 0 then split_part(split_part(who, '<', 2), '>', 1) else btrim(who) end) as address,
                 btrim(split_part(who, '<', 1), ' "') as name, position('<' in who) > 0 as named, at
          from seen
        )
        select address, coalesce((array_agg(name order by at desc) filter (where named and name <> ''))[1], '')
        from one
        where address like '%@%' and address not in (select lower(a.address) from mail_account a where a.owner_id = $1)
        group by address
        order by count(*) desc, max(at) desc, address
        limit $3
        """;

    protected override async ValueTask<Result<PersonHint[]>> Run(Call<string> c)
    {
        var text = c.In.Trim();
        if (text.Length is < 2 or > 100) return Array.Empty<PersonHint>();
        var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var rows = await c.Sql.QueryAsync(Sql, static r => new PersonHint(r.GetString(1), r.GetString(0)), c.Ct, c.UserId, pattern, Most);
        return rows.Where(p => ComposeChecks.IsAddress(p.Address)).ToArray();
    }
}
