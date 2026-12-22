using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Compose;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Outbox;

// The person's own mails that have not left (DECISIONS 38). Every statement names the owner (DATA-01): another person's row is "not found". A row in "sending" is in the worker's hands and cannot be changed.

internal static class OutboxErrors
{
    public static Error Gone => Error.NotFound("mail.outbox_gone", "This mail is not waiting any more.");
    public static Error Looking => Error.Conflict("mail.outbox_looking", "Mail is looking whether this mail was sent already. Try again in a few minutes.");
    public static Error Sending => Error.Conflict("mail.sending", "This mail is being sent right now.");

    /// <summary>The files of the row the person kept, then the newly chosen ones; the rest of the mail is what was typed, and the reply header stays.</summary>
    public static ComposeInput Merge(ComposeInput typed, IReadOnlyList<int> keep, string json, byte[][] files)
    {
        var old = OutboxPayload.Read(json);
        List<OutgoingFile> all = [];
        if (old is not null)
            for (var i = 0; i < old.Files.Count && i < files.Length; i++)
                if (keep.Contains(i)) all.Add(old.Files[i] with { Data = files[i] });
        all.AddRange(typed.Files);
        return typed with { Files = all, InReplyTo = old?.InReplyTo };
    }
}

[NoTool("the person's own outbox")]
public sealed class ReadOutboxMail : Service<Guid, OutboxView>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override async ValueTask<Result<OutboxView>> Run(Call<Guid> c)
    {
        var batch = c.Sql.Batch();
        var rows = batch.Add("select state, reason, due_at, account_id, payload::text from mail_outbox where id = $1 and owner_id = $2",
            static r => (State: r.GetString(0), Reason: r.IsDBNull(1) ? null : r.GetString(1), Due: r.GetFieldValue<DateTimeOffset>(2), Account: r.IsDBNull(3) ? (Guid?)null : r.GetGuid(3), Json: r.GetString(4)), c.In, c.UserId);
        var accounts = batch.Add("select id, coalesce(nullif(name, ''), address) from mail_account where owner_id = $1 order by lower(name), lower(address), id", static r => new FromChoice(r.GetGuid(0), r.GetString(1)), c.UserId);
        await batch.RunAsync(c.Ct);
        if (rows.Items.Count == 0) return OutboxErrors.Gone;
        var row = rows.Items[0];
        var mail = OutboxPayload.Read(row.Json) ?? new OutgoingMail([], [], [], "", "", null, []);          // a broken row shows what can be shown: nothing
        return new OutboxView(c.In, row.State, row.Reason, row.State == "waiting" && row.Reason is not null ? row.Due : null, mail.To, mail.Cc, mail.Bcc, mail.Subject, mail.Text,
            row.Account, [.. mail.Files.Select(f => f.Name)], accounts.Items);
    }
}

/// <summary>"Senden" on a mail of the outbox: in one transaction the old row goes and a new one is queued (a new Message-ID, ten seconds as always). Returns the new id.</summary>
[NoTool("the person's own outbox")]
public sealed class RequeueSend(TimeProvider clock, IServiceProvider services) : Service<OutboxEdit, Guid>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<Guid>> Run(Call<OutboxEdit> c)
    {
        var rows = await c.Tx.QueryAsync("select state, payload::text, files, account_id, unsure from mail_outbox where id = $1 and owner_id = $2 for update",
            static r => (State: r.GetString(0), Json: r.GetString(1), Files: r.GetFieldValue<byte[][]>(2), Account: r.IsDBNull(3) ? (Guid?)null : r.GetGuid(3), Unsure: r.GetInt16(4)), c.Ct, c.In.Id, c.UserId);
        if (rows.Count == 0) return OutboxErrors.Gone;
        var row = rows[0];
        if (row.State == "sending") return OutboxErrors.Sending;
        if (row.State == "waiting" && row.Unsure > 0) return OutboxErrors.Looking;          // it may have left: Mail is asking Sent, a new copy now could arrive twice
        var mail = OutboxErrors.Merge(c.In.Mail, c.In.Keep, row.Json, row.Files);
        if (ComposeChecks.Check(mail, requireTo: true).Error is { } wrong) return wrong;
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), c.UserId, mail.AccountId ?? row.Account, c.Ct);
        if (!from.Ok) return from.Error!;
        await c.Tx.ExecAsync("delete from mail_outbox where id = $1 and owner_id = $2", c.Ct, c.In.Id, c.UserId);
        return await OutboxStore.AddAsync(c.Tx, c.UserId, from.Value.Id, mail.ToMail(), clock.GetUtcNow().Add(OutboxWorker.Delay), c.Ct);
    }
}

/// <summary>"Entwurf" on a mail of the outbox: saved to the mailbox's drafts; the row goes only after the server has it. While that runs the row is held back, so it is not sent meanwhile.</summary>
[NoTool("the person's own outbox")]
public sealed class SaveOutboxDraft(NpgsqlDataSource db, TimeProvider clock, IServiceProvider services) : Service<OutboxEdit, uint>
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2), Hold = TimeSpan.FromMinutes(5);

    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    protected override async ValueTask<Result<uint>> Run(Call<OutboxEdit> c)
    {
        var rows = await db.QueryAsync("update mail_outbox set due_at = greatest(due_at, $3) where id = $1 and owner_id = $2 and state <> 'sending' returning payload::text, files, account_id",
            static r => (Json: r.GetString(0), Files: r.GetFieldValue<byte[][]>(1), Account: r.IsDBNull(2) ? (Guid?)null : r.GetGuid(2)), c.Ct, c.In.Id, c.UserId, clock.GetUtcNow() + Hold);
        if (rows.Count == 0)
            return (await db.QueryAsync("select 1 from mail_outbox where id = $1 and owner_id = $2", static r => r.GetInt32(0), c.Ct, c.In.Id, c.UserId)).Count > 0 ? OutboxErrors.Sending : OutboxErrors.Gone;
        var mail = OutboxErrors.Merge(c.In.Mail, c.In.Keep, rows[0].Json, rows[0].Files);
        if (ComposeChecks.Check(mail, requireTo: false).Error is { } wrong) return wrong;
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), c.UserId, mail.AccountId ?? rows[0].Account, c.Ct);
        if (!from.Ok) return from.Error!;
        if (services.GetService<IMailServerFactory>() is not { } factory) return ComposeAccounts.NotConnected;
        uint uid;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct))
        {
            limit.CancelAfter(Limit);
            try
            {
                await using var server = await factory.OpenAsync(c.UserId, from.Value.Id, limit.Token);
                if (server is null) return ComposeAccounts.NotConnected;
                uid = await server.SaveDraftAsync(mail.ToMail(), limit.Token);
            }
            catch (Exception) when (!c.Ct.IsCancellationRequested) { return Error.Conflict("mail.server_failed", "The mailbox did not answer."); }
        }
        await db.ExecAsync("delete from mail_outbox where id = $1 and owner_id = $2 and state <> 'sending'", CancellationToken.None, c.In.Id, c.UserId);
        return uid;
    }
}

/// <summary>"Verwerfen" after the confirm: the row goes.</summary>
[NoTool("the person's own outbox")]
public sealed class DiscardOutbox : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await c.Tx.ExecAsync("delete from mail_outbox where id = $1 and owner_id = $2 and state <> 'sending'", c.Ct, c.In, c.UserId) == 1) return new None();
        return (await c.Tx.QueryAsync("select 1 from mail_outbox where id = $1 and owner_id = $2", static r => r.GetInt32(0), c.Ct, c.In, c.UserId)).Count > 0 ? OutboxErrors.Sending : OutboxErrors.Gone;
    }
}

/// <summary>What the lists of mail say about the outbox: failed mails and mails that wait after a failed try, only the person's own.</summary>
[NoTool("the hint of the person's own lists")]
public sealed class ReadOutboxState : Service<None, OutboxState>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<OutboxState>> Run(Call<None> c)
    {
        var rows = await c.Sql.QueryAsync("""
            select count(*) filter (where state = 'failed')::int,
                   (array_agg(id order by due_at, id) filter (where state = 'failed'))[1],
                   count(*) filter (where state <> 'failed' and reason is not null)::int,
                   (array_agg(id order by due_at, id) filter (where state <> 'failed' and reason is not null))[1]
            from mail_outbox where owner_id = $1
            """, static r => new OutboxState(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetGuid(3)), c.Ct, c.UserId);
        return rows[0];
    }
}
