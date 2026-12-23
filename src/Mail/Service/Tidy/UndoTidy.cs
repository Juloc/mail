using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Mail.Tools;

namespace Mail.Tidy;

/// <summary>
/// "Rückgängig" for a mail the AI moved by itself: finds the mail in the label it went to by its Gmail id, however old it is there (<see cref="Organizer"/>), moves it back to the inbox and marks the row 'undone'.
/// It works whatever the mailbox's level is now (it takes back what the AI did). The mail will not be sorted again: the clean-up never judges a Gmail id twice. The labels the mail had before are given back. A mail that is not in the label any more leaves the row as it is (<c>tidy.undo_gone</c>);
/// one that is back in the inbox already (a first try whose answer was lost) is not moved again and the answer says so. A row without a Gmail id is refused (<see cref="Organizer.NoIdentity"/>).
/// Also the Undo of <c>apply_tidy</c> with "dismiss": a dropped proposal is open again (nothing moves). Any other row is "not found", so the undo never changes what the call left alone.
/// </summary>
[Tool]
public sealed class UndoTidy(DataSources data, SyncRound round, IMailServerFactory factory, TimeProvider clock) : Service<Guid, Undone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<Undone>> Run(Call<Guid> c)
    {
        var row = (await c.Tx.QueryAsync("select account_id, gmail_id, target_id, labels from mail_tidy where owner_id = $1 and id = $2 and state = 'moved'",
            static r => (Account: r.GetGuid(0), GmailId: r.GetString(1), Target: r.GetString(2), Labels: r.GetFieldValue<string[]>(3)), c.Ct, c.UserId, c.In)).FirstOrDefault();
        if (row.Target is null)
        {
            // not a move: a dropped proposal is opened again (the undo of apply_tidy with "dismiss"); anything else is not there
            if (await c.Tx.ExecAsync("update mail_tidy set state = 'proposed', decided = null where owner_id = $1 and id = $2 and state = 'dismissed'", c.Ct, c.UserId, c.In) == 0) return Error.NotFound("tidy.not_found", "This move is not there (anymore).");
            c.Changed("undo", "tidy", c.In.ToString("D"), null, null);
            return new Undone(1, 1, "The proposal is open again.");
        }
        if (row.GmailId.Length == 0) return Organizer.NoIdentity;
        var inbox = (await c.Tx.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), c.Ct, c.UserId, row.Account)).FirstOrDefault();
        bool movedNow, retry;
        try
        {
            var server = await factory.OpenAsync(c.UserId, row.Account, c.Ct);
            if (server is null || inbox is null) return MailAccess.NotConnected;
            await using (server)
            {
                using var held = await Organizer.HoldAsync(round, data.Write, c.UserId, row.Account, [row.GmailId], [row.Target, inbox], c.Ct);
                var step = await Organizer.MoveOrFindAsync(data.Write, c.UserId, row.Account, server, row.Target, inbox, [row.GmailId], c.Ct);
                if (step.There.Length == 0) return Error.Conflict("tidy.undo_gone", "The mail is not in that label any more.");
                movedNow = step.Moved.Count > 0;
                var labels = new Dictionary<string, string[]> { [row.GmailId] = row.Labels };
                retry = await Organizer.GiveBackLabelsAsync(data.Write, c.UserId, row.Account, server, inbox, labels, c.Ct) is null;
                await Organizer.CacheBackAsync(server, c.Tx, c.UserId, row.Account, row.Target, inbox, step.There, c.Ct);
            }
        }
        catch (MailServerException) { return Organizer.ServerFailed; }
        // the mail is back, but its labels could not be: the row stays, so the Undo can be run again
        if (retry) return new Undone(1, 1, "The mail is in the inbox again, but the mailbox did not answer for its labels: run the undo again.", true);
        await c.Tx.ExecAsync("update mail_tidy set state = 'undone', decided = $3 where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In, clock.GetUtcNow());
        c.Changed("undo", "tidy", c.In.ToString("D"), null, null);
        return new Undone(1, 1, movedNow ? "Taken back: the mail is in the inbox again." : "The mail was in the inbox again already, so nothing was moved twice.");
    }
}
