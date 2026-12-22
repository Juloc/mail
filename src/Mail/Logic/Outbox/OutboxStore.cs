using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using MimeKit.Utils;

namespace Mail.Outbox;

/// <summary>Putting a mail into the outbox, for "Senden", for sending a mail again and for the AI's approved proposal.</summary>
public static class OutboxStore
{
    /// <summary>A new waiting row of the person that leaves at <paramref name="due"/>. Its Message-ID is made here, once: every try sends the same one, so Sent can be asked for it.</summary>
    public static async ValueTask<Guid> AddAsync(SqlTx tx, Guid owner, Guid account, OutgoingMail mail, DateTimeOffset due, CancellationToken ct, Guid? key = null)
    {
        var id = key ?? Ids.New();
        var (json, files) = OutboxPayload.Pack(mail with { MessageId = null });
        const string sql = "insert into mail_outbox (id, owner_id, account_id, payload, files, due_at, message_id) values ($1, $2, $3, $4::jsonb, $5, $6, $7) on conflict (id) do nothing";
        if (await tx.ExecAsync(sql, ct, id, owner, account, json, files, due, MimeUtils.GenerateMessageId()) == 1) return id;
        // the same form a second time (a double click): the mail is queued already. An id of another person's row is just taken: a new one
        if ((await tx.QueryAsync("select 1 from mail_outbox where id = $1 and owner_id = $2", static r => r.GetInt32(0), ct, id, owner)).Count > 0) return id;
        id = Ids.New();
        await tx.ExecAsync(sql, ct, id, owner, account, json, files, due, MimeUtils.GenerateMessageId());
        return id;
    }
}
