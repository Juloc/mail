using Base.Core;
using Base.Service;

namespace Mail.Compose;

/// <summary>The "Rückgängig" of the sending toast: deletes the person's own waiting mail. Once the delay is over (or the mail has been tried, or it is another person's) the answer is 404 and nothing changes. A tool too: it takes back any mail of the caller that still waits for its first try, whoever put it into the outbox.</summary>
[Tool]
public sealed class UndoSend(TimeProvider clock) : Service<Guid, None>
{
    // GoesOut false: only takes a waiting mail back out of the person's own outbox; nothing leaves (its name alone says "send")
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync("delete from mail_outbox where id = $1 and owner_id = $2 and state = 'waiting' and attempts = 0 and due_at > $3", c.Ct, c.In, c.UserId, clock.GetUtcNow()) == 1
            ? new None()
            : Error.NotFound("mail.undo_gone", "The mail has already left or is not yours.");
}
