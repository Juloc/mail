using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using MimeKit.Utils;

namespace Mail.Outbox;

/// <summary>Putting a mail into the outbox, for "Senden", for sending a mail again and for the AI's approved proposal.</summary>
public static class OutboxStore
{
    /// <summary>A new waiting row of the person that leaves at <paramref name="due"/>. Its Message-ID is made here, once: every try sends the same one, so Sent can be asked for it.</summary>
    public static async ValueTask<Guid> AddAsync(SqlTx tx, Guid owner, Guid account, OutgoingMail mail, DateTimeOffset due, CancellationToken ct)
    {
        var id = Ids.New();
        var (json, files) = OutboxPayload.Pack(mail with { MessageId = null });
        await tx.ExecAsync("insert into mail_outbox (id, owner_id, account_id, payload, files, due_at, message_id) values ($1, $2, $3, $4::jsonb, $5, $6, $7)",
            ct, id, owner, account, json, files, due, MimeUtils.GenerateMessageId());
        return id;
    }
}
