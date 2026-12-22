using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Tidy;

/// <summary>
/// What the person's "Verschieben" / "Verwerfen" and the AI's <c>apply_tidy</c> both do with open tidy proposals (one set of rules, C-14): <see cref="TidyPick.Dismiss"/> marks them 'dismissed' and nothing else. <see cref="TidyPick.Move"/> moves them
/// into their label: first the level of each mailbox is read again (off refuses everything and nothing moves, <c>mail.cleanup_off</c>), then every mail must still be in the inbox with the same Gmail id and the label must still exist; a mail that is gone
/// is marked 'dismissed' and counted as gone. Only the caller's own open proposals count; another person's id is simply not found (DATA-01, DATA-03). Takes the caller's transaction and never opens one (SVC-01).
/// </summary>
internal static class TidyApply
{
    private sealed record Open(Guid Id, Guid Account, long Uid, string GmailId, string Target, string Level);

    public static async ValueTask<Result<TidyDone>> RunAsync(SqlTx tx, IMailServerFactory factory, DateTimeOffset now, Guid owner, string act, IReadOnlyCollection<Guid> wanted, CancellationToken ct)
    {
        var ids = wanted.Distinct().ToArray();
        if (act == TidyPick.Dismiss)
            return new TidyDone(await tx.ExecAsync("update mail_tidy set state = 'dismissed', decided = $3 where owner_id = $1 and state = 'proposed' and id = any($2)", ct, owner, ids, now), 0);

        var open = await tx.QueryAsync("""
            select t.id, t.account_id, t.uid, t.gmail_id, t.target_id, a.cleanup
            from mail_tidy t join mail_account a on a.id = t.account_id and a.owner_id = t.owner_id
            where t.owner_id = $1 and t.state = 'proposed' and t.id = any($2) order by t.account_id, t.uid
            """, static r => new Open(r.GetGuid(0), r.GetGuid(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5)), ct, owner, ids);
        if (open.Count == 0) return Error.Conflict("tidy.not_open", "These proposals are not open any more.");
        if (open.Any(o => o.Level == Cleanup.Off)) return MailAccess.CleanupOff;

        List<Guid> moved = [], gone = [];
        foreach (var account in open.GroupBy(o => o.Account))
        {
            var inbox = (await tx.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), ct, owner, account.Key)).FirstOrDefault();
            var server = await factory.OpenAsync(owner, account.Key, ct);
            if (server is null || inbox is null) return MailAccess.NotConnected;
            await using (server)
            {
                var folders = (await server.FoldersAsync(ct)).Where(f => f.Role == "label").Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                var ready = new List<Open>();
                foreach (var o in account)
                {
                    var header = await MailAccess.FindAsync(server, inbox, (uint)o.Uid, ct);
                    if (header is null || !folders.Contains(o.Target) || (o.GmailId.Length > 0 && header.GmailId.Length > 0 && o.GmailId != header.GmailId)) gone.Add(o.Id);
                    else ready.Add(o);
                }
                foreach (var target in ready.GroupBy(o => o.Target, StringComparer.Ordinal))
                {
                    await server.MoveAsync(inbox, [.. target.Select(o => (uint)o.Uid)], target.Key, ct);
                    moved.AddRange(target.Select(o => o.Id));
                    await tx.ExecAsync("update mail_tidy set state = 'moved', decided = $3 where owner_id = $1 and id = any($2)", ct, owner, target.Select(o => o.Id).ToArray(), now);
                }
            }
        }
        if (gone.Count > 0) await tx.ExecAsync("update mail_tidy set state = 'dismissed', decided = $3 where owner_id = $1 and id = any($2)", ct, owner, gone.ToArray(), now);
        return new TidyDone(moved.Count, gone.Count);
    }
}
