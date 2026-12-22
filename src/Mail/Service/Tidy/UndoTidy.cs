using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Tidy;

/// <summary>
/// "Rückgängig" for a mail the AI moved by itself: finds the mail in the label it went to (by its Gmail id, else by sender and subject among the newest 200 of the label), moves it back to the inbox and marks the row 'undone'.
/// It works whatever the mailbox's level is now (it takes back what the AI did). The mail will not be sorted again: the candidates skip a Gmail id that was undone. A mail that is not in the label any more leaves the row as it is (<c>tidy.undo_gone</c>).
/// Also the Undo of <c>apply_tidy</c> with "dismiss": a dropped proposal is open again (nothing moves). Any other row is "not found", so the undo never changes what the call left alone.
/// </summary>
[Tool]
public sealed class UndoTidy(IMailServerFactory factory, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var row = (await c.Tx.QueryAsync("select account_id, gmail_id, target_id, from_text, subject from mail_tidy where owner_id = $1 and id = $2 and state = 'moved'",
            static r => (Account: r.GetGuid(0), GmailId: r.GetString(1), Target: r.GetString(2), From: r.GetString(3), Subject: r.GetString(4)), c.Ct, c.UserId, c.In)).FirstOrDefault();
        if (row.Target is null)
        {
            // not a move: a dropped proposal is opened again (the undo of apply_tidy with "dismiss"); anything else is not there
            if (await c.Tx.ExecAsync("update mail_tidy set state = 'proposed', decided = null where owner_id = $1 and id = $2 and state = 'dismissed'", c.Ct, c.UserId, c.In) == 0) return Error.NotFound("tidy.not_found", "This move is not there (anymore).");
            c.Changed("undo", "tidy", c.In.ToString("D"), null, null);
            return new None();
        }
        var inbox = (await c.Tx.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), c.Ct, c.UserId, row.Account)).FirstOrDefault();
        var server = await factory.OpenAsync(c.UserId, row.Account, c.Ct);
        if (server is null || inbox is null) return MailAccess.NotConnected;
        await using (server)
        {
            var inLabel = await server.HeadersBeforeAsync(row.Target, uint.MaxValue, 200, c.Ct);
            var mail = inLabel.OrderByDescending(h => h.Uid).FirstOrDefault(h => row.GmailId.Length > 0 ? h.GmailId == row.GmailId : h.Subject == row.Subject && h.From == row.From);
            if (mail is null) return Error.Conflict("tidy.undo_gone", "The mail is not in that label any more.");
            await server.MoveAsync(row.Target, [mail.Uid], inbox, c.Ct);
        }
        await c.Tx.ExecAsync("update mail_tidy set state = 'undone', decided = $3 where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In, clock.GetUtcNow());
        c.Changed("undo", "tidy", c.In.ToString("D"), null, null);
        return new None();
    }
}
