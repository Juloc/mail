using Base.Accounts;
using Base.Data;

namespace Mail.Outbox;

/// <summary>
/// A person whose access ends sends nothing more (AUTH-14): what waited to leave stays in their outbox as not sent, so it does not leave by itself when they come back. A mail that may already have left keeps saying so.
/// The connections to their mailboxes end by themselves: only an owner whose access holds is opened (<see cref="Mail.Data.Mailbox.Access"/>).
/// </summary>
public sealed class MailAccessEnding : IAccessEnding
{
    public async Task EndAsync(SqlTx tx, Guid person, CancellationToken ct)
    {
        await tx.ExecAsync("delete from mail_text where owner_id = $1", ct, person);          // the kept texts go at once (DECISIONS 74)
        await tx.ExecAsync("update mail_outbox set state = 'failed', reason = case when unsure > 0 then $2 else $3 end, started = null where owner_id = $1 and state = 'waiting'",
            ct, person, Mail.Data.Mailbox.SendReason.Unsure, Mail.Data.Mailbox.SendReason.AccessEnded);
    }
}
