using Base.Data;
using Mail.Data.Mailbox;
using Mail.Sync;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// The steps of a look-through that need no AI (DECISIONS 64): the pattern and the word about money of every cached head, the List-Unsubscribe mark of each folder (one search, only for heads that have none yet) and the sorts the
/// rules can judge. Each step does only what is not done yet, so a look-through that was cut off goes on where it was. Every statement names its owner; logs hold codes and roles only.
/// </summary>
public sealed class LookSteps(NpgsqlDataSource db, IMailServerFactory factory, SyncRound round, TimeProvider clock, ILogger<LookSteps> log)
{
    public const int Batch = 2000;

    /// <summary>
    /// The List-Unsubscribe mark alone makes a newsletter only of a sender with at least so many news (mails in the copy, and kinds judged before: what was tidied has left the copy), and at least twice as many news as mails about orders,
    /// contracts or the account. The other marked mails are judged by nobody, so the AI is asked.
    /// </summary>
    public const int Regular = 3;

    /// <summary>Folders whose mails are never in a group, so nothing is asked about them.</summary>
    private const string Outside = "('sent', 'drafts', 'trash', 'junk', 'archive')";

    // the heads of one account's inbox alone, which is what a rule asks for when new mail has come
    private const string InboxOf = "($2::uuid is null or (h.account_id = $2 and (h.account_id, h.folder_id) in (select account_id, folder_id from mail_sync where owner_id = $1 and role = 'inbox')))";

    /// <summary>Looks at one batch of heads that have no pattern or signs yet (of everything, or of the inbox of <paramref name="inboxOf"/>); true when there may be more.</summary>
    public async Task<bool> ReadBatchAsync(Guid owner, CancellationToken ct, Guid? inboxOf = null)
    {
        var rows = await db.QueryAsync($"select h.account_id, h.folder_id, h.uid, h.subject, h.snippet from mail_header h where h.owner_id = $1 and (h.pattern is null or h.signs is null) and {InboxOf} limit $3",
            static r => (Account: r.GetGuid(0), Folder: r.GetString(1), Uid: r.GetInt64(2), Subject: r.GetString(3), Snippet: r.GetString(4)), ct, owner, inboxOf, Batch);
        if (rows.Count == 0) return false;
        await db.ExecAsync("""
            update mail_header h set pattern = n.pattern, bill = n.bill, signs = n.signs
            from unnest($2::uuid[], $3::text[], $4::bigint[], $5::text[], $6::smallint[], $7::smallint[]) as n(account_id, folder_id, uid, pattern, bill, signs)
            where h.owner_id = $1 and h.account_id = n.account_id and h.folder_id = n.folder_id and h.uid = n.uid
            """, ct, owner, rows.Select(r => r.Account).ToArray(), rows.Select(r => r.Folder).ToArray(), rows.Select(r => r.Uid).ToArray(),
            rows.Select(r => SubjectPattern.Of(r.Subject)).ToArray(), rows.Select(r => (short)SortRules.Money(r.Subject, r.Snippet)).ToArray(),
            rows.Select(r => (short)MailSigns.Of(r.Subject, r.Snippet)).ToArray());
        return rows.Count == Batch;
    }

    /// <summary>Asks each mailbox which of the heads without a mark are of a mailing list. A folder or a mailbox that does not answer is left for the next look-through.</summary>
    public async Task MarkAsync(Guid owner, Func<Task<bool>> goOn, CancellationToken ct, Guid? inboxOf = null)
    {
        var folders = await db.QueryAsync($"""
            select h.account_id, h.folder_id, s.role, min(h.uid), max(h.uid), coalesce(s.uid_validity, 0)
            from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id
            where h.owner_id = $1 and h.unsub is null and s.role not in {Outside} and {InboxOf}
            group by h.account_id, h.folder_id, s.role, s.uid_validity order by h.account_id, h.folder_id
            """, static r => (Account: r.GetGuid(0), Folder: r.GetString(1), Role: r.GetString(2), From: r.GetInt64(3), To: r.GetInt64(4), Validity: r.GetInt64(5)), ct, owner, inboxOf);
        foreach (var account in folders.GroupBy(f => f.Account))
        {
            IMailServer? server = null;
            try
            {
                server = await factory.OpenAsync(owner, account.Key, ct);
                if (server is null) continue;
                foreach (var f in account)
                {
                    if (!await goOn()) return;
                    try
                    {
                        using var held = await round.HoldAsync(account.Key, [f.Folder], ct);
                        var hits = await server.UnsubscribableAsync(f.Folder, (uint)f.From, (uint)f.To, ct);
                        // new numbers since the copy was made: the sync reads the folder again first
                        if (f.Validity != 0 && hits.Validity != 0 && hits.Validity != f.Validity) continue;
                        await db.ExecAsync("update mail_header set unsub = uid = any($6) where owner_id = $1 and account_id = $2 and folder_id = $3 and uid >= $4 and uid <= $5 and unsub is null",
                            ct, owner, account.Key, f.Folder, f.From, f.To, hits.Uids.Select(u => (long)u).ToArray());
                    }
                    catch (Exception e) when (!SyncFailure.IsStop(e, ct))
                    {
                        log.LogWarning("The search for mailing lists failed in a folder of role {Role}: {Cause}.", f.Role, SyncFailure.Cause(e));
                        if (SyncFailure.IsDeadConnection(e)) break;
                    }
                }
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("A mailbox could not be asked for its mailing lists: {Cause}.", SyncFailure.Cause(e)); }
            finally { if (server is not null) await server.DisposeAsync(); }
        }
    }

    /// <summary>Judges every sort without a judgment that the plain rules can name (<see cref="SortRules.GroupOf"/>).</summary>
    public async Task ApplyRulesAsync(Guid owner, CancellationToken ct, Guid? inboxOf = null)
    {
        var sorts = await db.QueryAsync($"""
            select h.account_id, h.sender, h.pattern, min(h.subject), coalesce(bool_or(h.unsub), false), max(h.bill)
            from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id
            where h.owner_id = $1 and h.pattern is not null and h.sender <> '' and s.role not in {Outside} and {InboxOf}
              and not exists (select 1 from mail_sort x where x.owner_id = $1 and x.account_id = h.account_id and x.sender = h.sender and x.pattern = h.pattern)
            group by h.account_id, h.sender, h.pattern
            """, static r => (Account: r.GetGuid(0), Sender: r.GetString(1), Pattern: r.GetString(2), Subject: r.GetString(3), Unsub: r.GetBoolean(4), Bill: r.GetInt16(5)), ct, owner, inboxOf);
        var judged = sorts.Select(s => (s.Account, s.Sender, s.Pattern, Group: SortRules.GroupOf(s.Sender, s.Subject, s.Unsub, s.Bill))).Where(s => s.Group is not null).ToList();
        if (judged.Any(s => s.Group == Groups.Newsletters))
        {
            var regular = (await db.QueryAsync($"""
                with news as (
                    select h.account_id, h.sender, count(distinct h.gmail_id) filter (where h.signs & {MailSigns.NoNews} = 0 and h.bill = {SortRules.NoMoney}) as yes,
                           count(distinct h.gmail_id) filter (where h.signs & {MailSigns.NoNews} <> 0 or h.bill <> {SortRules.NoMoney}) as no
                    from mail_header h where h.owner_id = $1 and h.unsub and h.sender = any($2) group by h.account_id, h.sender),
                before as (select account_id, sender, count(*) as kinds from mail_sort where owner_id = $1 and grp = '{Groups.Newsletters}' and sender = any($2) group by account_id, sender)
                select n.account_id, n.sender from news n left join before b on b.account_id = n.account_id and b.sender = n.sender
                where n.yes + coalesce(b.kinds, 0) >= greatest({Regular}, 2 * n.no)
                """, static r => (r.GetGuid(0), r.GetString(1)), ct, owner, judged.Where(s => s.Group == Groups.Newsletters).Select(s => s.Sender).Distinct().ToArray())).ToHashSet();
            judged.RemoveAll(s => s.Group == Groups.Newsletters && !regular.Contains((s.Account, s.Sender)));
        }
        await StoreAsync(owner, [.. judged.Select(s => (s.Account, s.Sender, s.Pattern, s.Group!))], JudgedBy.Rule, ct);
    }

    /// <summary>Remembers judgments; a sort judged before stays as it was, only the AI's word replaces "newsletter by the header".</summary>
    public async Task StoreAsync(Guid owner, IReadOnlyList<(Guid Account, string Sender, string Pattern, string Group)> sorts, string by, CancellationToken ct)
    {
        if (sorts.Count == 0) return;
        await db.ExecAsync("""
            insert into mail_sort (owner_id, account_id, sender, pattern, grp, judged_by, made)
            select $1, n.account_id, n.sender, n.pattern, n.grp, $6, $7
            from unnest($2::uuid[], $3::text[], $4::text[], $5::text[]) as n(account_id, sender, pattern, grp)
            join mail_account a on a.id = n.account_id and a.owner_id = $1
            on conflict (owner_id, account_id, sender, pattern) do update set grp = excluded.grp, judged_by = excluded.judged_by, made = excluded.made
              where mail_sort.judged_by = 'rule' and mail_sort.grp = 'newsletters' and excluded.judged_by = 'ai'
            """, ct, owner, sorts.Select(s => s.Account).ToArray(), sorts.Select(s => s.Sender).ToArray(), sorts.Select(s => s.Pattern).ToArray(), sorts.Select(s => s.Group).ToArray(), by, clock.GetUtcNow());
    }
}
