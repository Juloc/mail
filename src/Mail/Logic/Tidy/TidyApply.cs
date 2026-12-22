using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Mail.Tools;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// What the person's "Verschieben" / "Verwerfen" and the AI's <c>apply_tidy</c> both do with open tidy proposals (one set of rules, C-14): <see cref="TidyPick.Dismiss"/> marks them 'dismissed' and nothing else. <see cref="TidyPick.Move"/> moves them
/// into their label: first the level of each mailbox is read again (off refuses everything and nothing moves, <c>mail.cleanup_off</c>), then each mail is moved by its Gmail id, wherever its number is now (<see cref="Organizer"/>); the label must still exist.
/// A mail that is neither in the inbox nor in its label is marked 'dismissed' and counted as gone. One that is in its label already is counted as such and nothing moves twice: when an earlier try of this very proposal moved it (its answer was lost) it is marked 'moved', with its Undo; when somebody else filed it, it is marked 'dismissed' and no Undo takes it anywhere.
/// A proposal without a Gmail id refuses the whole call (<see cref="Organizer.NoIdentity"/>). When the mailbox fails after something was moved, the answer is a result that says so: what moved is written down, the rest stays open for a second try.
/// Only the caller's own open proposals count; another person's id is simply not found (DATA-01, DATA-03). Takes the caller's transaction and never opens one (SVC-01).
/// </summary>
internal static class TidyApply
{
    private sealed record Open(Guid Id, Guid Account, string GmailId, string Target, string Level);

    public static async ValueTask<Result<TidyDone>> RunAsync(SqlTx tx, NpgsqlDataSource db, SyncRound round, IMailServerFactory factory, DateTimeOffset now, Guid owner, string act, IReadOnlyCollection<Guid> wanted, CancellationToken ct)
    {
        var ids = wanted.Distinct().ToArray();
        if (act == TidyPick.Dismiss)
            return new TidyDone(await tx.ExecAsync("update mail_tidy set state = 'dismissed', decided = $3 where owner_id = $1 and state = 'proposed' and id = any($2)", ct, owner, ids, now), 0);

        var open = await tx.QueryAsync("""
            select t.id, t.account_id, t.gmail_id, t.target_id, a.cleanup
            from mail_tidy t join mail_account a on a.id = t.account_id and a.owner_id = t.owner_id
            where t.owner_id = $1 and t.state = 'proposed' and t.id = any($2) order by t.account_id, t.uid
            """, static r => new Open(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4)), ct, owner, ids);
        if (open.Count == 0) return Error.Conflict("tidy.not_open", "These proposals are not open any more.");
        if (open.Any(o => o.Level == Cleanup.Off)) return MailAccess.CleanupOff;
        if (open.Any(o => o.GmailId.Length == 0)) return Organizer.NoIdentity;

        List<Guid> gone = [];
        List<Guid> filed = [];          // in their label without this step: told as such, and no Undo takes them anywhere
        var moved = 0;
        var already = 0;
        Error? failed = null;
        foreach (var account in open.GroupBy(o => o.Account))          // a mailbox that fails does not stop the others
        {
            var inbox = (await tx.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), ct, owner, account.Key)).FirstOrDefault();
            try
            {
                var server = await factory.OpenAsync(owner, account.Key, ct);
                if (server is null || inbox is null) { failed ??= MailAccess.NotConnected; continue; }
                await using (server)
                {
                    // every folder of this mailbox's mails at once, before anything is written for it (SyncRound.HoldAsync)
                    using var held = await Organizer.HoldAsync(round, db, owner, account.Key, [.. account.Select(o => o.GmailId)], [inbox, .. account.Select(o => o.Target)], ct);
                    var folders = (await server.FoldersAsync(ct)).Where(f => f.Role == "label").Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var target in account.GroupBy(o => o.Target, StringComparer.Ordinal))
                    {
                        if (!folders.Contains(target.Key)) { gone.AddRange(target.Select(o => o.Id)); continue; }
                        var steps = target.DistinctBy(o => o.GmailId).ToDictionary(o => o.GmailId, o => o.Id, StringComparer.Ordinal);
                        var route = new Organizer.Route(db, owner, account.Key, inbox, target.Key);
                        var step = await Organizer.MoveMailsAsync(server, route, [.. steps.Keys], id => steps[id], ct);
                        var ours = step.Ours;
                        foreach (var o in target)
                        {
                            if (ours.TryGetValue(o.GmailId, out var labels))
                                await tx.ExecAsync("update mail_tidy set state = 'moved', decided = $3, labels = $4 where owner_id = $1 and id = $2", ct, owner, o.Id, now, labels);
                            if (step.Moved.ContainsKey(o.GmailId)) moved++;
                            else if (step.Earlier.ContainsKey(o.GmailId) || step.Already.Contains(o.GmailId)) already++;
                            if (step.Already.Contains(o.GmailId)) filed.Add(o.Id);
                            else if (step.Gone.Contains(o.GmailId)) gone.Add(o.Id);
                        }
                        if (step.There.Length > 0) await tx.ExecAsync(Organizer.ForgetSql, ct, owner, account.Key, inbox, step.There);
                        if (ours.Count > 0) await Organizer.ForgetTriesAsync(tx, route, [.. ours.Keys], ct);
                        if (!step.Checked) failed ??= Organizer.ServerFailed;
                    }
                }
            }
            catch (MailServerException) { failed ??= Organizer.ServerFailed; }
        }
        if (failed is not null && moved + already == 0) return failed;          // nothing happened in the mailbox: an error, and nothing is written
        if (gone.Count + filed.Count > 0) await tx.ExecAsync("update mail_tidy set state = 'dismissed', decided = $3 where owner_id = $1 and id = any($2)", ct, owner, gone.Concat(filed).ToArray(), now);
        return new TidyDone(moved, gone.Count, open.Count - moved - already - gone.Count, already);
    }
}
