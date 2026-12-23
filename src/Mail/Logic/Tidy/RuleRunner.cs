using System.Collections.Concurrent;
using Base.Core;
using Base.Data;
using Mail.Sync;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// "Ab jetzt immer" (DECISIONS 61): the mail of an inbox that arrived since a rule was made is moved as the rule says, once it is as old as its group asks, with every guard of <see cref="GroupSql"/> but the 14 days: right after
/// new mail is in the copy, and once an hour for what has become due (<see cref="RunDueAsync"/>). A sender's own
/// rule wins over a group's. The rules never ask the AI: a mail belongs to a group when its sort was judged before, or the plain rules name it. What is moved stands in the run of the rule and day, which is taken back like any
/// run. A mail a rule once took, or one that was brought back into the inbox, is never taken again.
/// </summary>
public sealed class RuleRunner(NpgsqlDataSource db, LookSteps steps, CleanRound clean, TimeProvider clock, ILogger<RuleRunner> log)
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _one = new();

    private sealed record Found(string GmailId, string Sender, string Group, Guid Rule, string Target, string Folder);

    /// <summary>A mail a rule may take, before its wait: <paramref name="Kind"/> is the group its sort was judged into (null: nobody judged), <paramref name="ByHeader"/>: only its List-Unsubscribe header made it a newsletter.</summary>
    private sealed record Candidate(Found Mail, string? Kind, bool ByHeader, DateTimeOffset Arrived, string Subject);

    private static readonly string FindSql = GroupSql.With + $"""
        , chosen as (
            select i.account_id, i.gmail_id, i.sender, i.grp, r.id as rule, r.target, r.folder, i.grp as kind, coalesce(i.grp = '{Groups.Newsletters}' and i.judged_by = '{JudgedBy.Rule}', false) as by_header, i.arrived, i.row_id
            from item i join mail_rule r on r.owner_id = $1 and r.grp = i.grp
            where i.account_id = $3 and i.inbox_folder is not null and i.arrived >= r.created
              and i.sender not in (select s.sender from mail_rule_sender s where s.owner_id = $1 and s.own)
              and (r.id, i.sender) not in (select s.rule_id, s.sender from mail_rule_sender s where s.owner_id = $1 and s.excluded)
            union all
            select f.account_id, f.gmail_id, f.sender, '', r.id, r.target, r.folder,
                   case when x.judged_by = '{JudgedBy.Rule}' and x.grp = '{Groups.Newsletters}' and not f.unsub then null else x.grp end,
                   coalesce(x.grp = '{Groups.Newsletters}' and x.judged_by = '{JudgedBy.Rule}', false), f.arrived, f.row_id
            from free f join mail_rule_sender s on s.owner_id = $1 and s.own and s.sender = f.sender join mail_rule r on r.id = s.rule_id and r.owner_id = $1
            left join mail_sort x on x.owner_id = $1 and x.account_id = f.account_id and x.sender = f.sender and x.pattern = f.pattern
            where f.account_id = $3 and f.inbox_folder is not null and f.arrived >= r.created
              and f.sender not in (select n.sender from mail_sort_no n where n.owner_id = $1 and n.sender <> '')
              and f.gmail_id not in (select n.gmail_id from mail_sort_no n where n.owner_id = $1 and n.account_id = $3))
        select c.gmail_id, c.sender, c.grp, c.rule, c.target, c.folder, c.kind, c.by_header, c.arrived, h.subject
        from chosen c join mail_header h on h.owner_id = $1 and h.row_id = c.row_id::uuid
        where c.gmail_id not in (select t.gmail_id from mail_clean_item t join mail_clean_run u on u.id = t.run_id and u.rule_id is not null where t.owner_id = $1 and t.account_id = $3)
          and c.gmail_id not in (select l.gmail_id from mail_tidy_leave l where l.owner_id = $1 and l.account_id = $3)
        """;

    /// <summary>
    /// What is due now: a mail waits as its group says (<see cref="Groups.WaitDays"/>). A newsletter by the header alone whose subject speaks of a parcel, an order, a delivery, an appointment or money waits for the AI's look:
    /// a group rule leaves it, a sender's rule treats it as judged by nobody.
    /// </summary>
    private static Found? Due(Candidate c, DateTimeOffset now)
    {
        var kind = c.Kind;
        if (c.ByHeader && SortRules.SpeaksOfMore(c.Subject))
        {
            if (c.Mail.Group.Length > 0) return null;
            kind = null;
        }
        return c.Arrived <= now.AddDays(-Groups.WaitDays(kind)) ? c.Mail : null;
    }

    /// <summary>The hourly pass: the mails whose wait is over, and what could not be moved last time, for everybody's rules.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        foreach (var (owner, account) in await db.QueryAsync("select a.owner_id, a.id from mail_account a where a.owner_id in (select owner_id from mail_rule) order by 1, 2", static r => (r.GetGuid(0), r.GetGuid(1)), ct))
        {
            ct.ThrowIfCancellationRequested();
            // a move the mailbox refused or could not be reached for is tried again; only a rule's runs, never the person's own
            await db.ExecAsync("""
                with again as (
                    update mail_clean_item i set state = 'waiting', reason = '' from mail_clean_run r
                    where r.id = i.run_id and r.owner_id = $1 and r.rule_id is not null and r.undo is null and i.account_id = $2 and i.state = 'failed' returning i.run_id)
                update mail_clean_run set state = 'running', updated = $3, finished = null where owner_id = $1 and id in (select run_id from again)
                """, ct, owner, account, clock.GetUtcNow());
            await ApplyAsync(owner, account, ct);
        }
    }

    /// <summary>Runs the person's rules on the new mail of one account. A fault is logged and left for the next new mail; only a stop is thrown.</summary>
    public async Task ApplyAsync(Guid owner, Guid account, CancellationToken ct)
    {
        if ((await db.QueryAsync("select 1 from mail_rule where owner_id = $1 limit 1", static r => r.GetInt32(0), ct, owner)).Count == 0) return;
        var gate = _one.GetOrAdd(owner, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            while (await steps.ReadBatchAsync(owner, ct, account)) ct.ThrowIfCancellationRequested();
            await steps.MarkAsync(owner, static () => Task.FromResult(true), ct, account);
            await steps.ApplyRulesAsync(owner, ct, account);
            var candidates = await db.QueryAsync(FindSql, static r => new Candidate(new Found(r.GetString(0), r.GetString(1), r.GetString(2), r.GetGuid(3), r.GetString(4), r.GetString(5)),
                r.IsDBNull(6) ? null : r.GetString(6), r.GetBoolean(7), r.GetFieldValue<DateTimeOffset>(8), r.GetString(9)), ct, owner, GroupSql.AnyAge(clock), account);
            var now = clock.GetUtcNow();
            var found = candidates.Select(c => Due(c, now)).OfType<Found>().ToList();
            foreach (var rule in found.GroupBy(f => f.Rule)) await KeepAsync(owner, account, rule.Key, [.. rule], ct);
            // also what a run of a rule could not move last time (the mailbox did not answer)
            foreach (var run in await db.QueryAsync("select id from mail_clean_run where owner_id = $1 and rule_id is not null and state = 'running' and undo is null", static r => r.GetGuid(0), ct, owner))
            {
                var finished = await clean.MoveAsync(owner, run, async () => (await db.QueryAsync("select 1 from mail_clean_run where owner_id = $1 and id = $2 and state = 'running' and undo is null", static r => r.GetInt32(0), ct, owner, run)).Count == 1, ct);
                if (finished) await db.ExecAsync("update mail_clean_run set state = 'done', updated = $3, finished = $3 where owner_id = $1 and id = $2 and state = 'running'", ct, owner, run, clock.GetUtcNow());
            }
        }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The rules of Aufräumen failed: {Cause}.", SyncFailure.Cause(e)); }
        finally { gate.Release(); }
    }

    /// <summary>Puts what a rule found into its run of the day, and notes the senders a group rule meets for the first time.</summary>
    private async Task KeepAsync(Guid owner, Guid account, Guid rule, IReadOnlyList<Found> mails, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await clean.PurgeAsync(owner, ct);
        var run = (await db.QueryAsync("""
            insert into mail_clean_run (id, owner_id, rule_id, day, state, created, updated) values ($1, $2, $3, $4, 'running', $5, $5)
            on conflict (owner_id, rule_id, day) where rule_id is not null and undo is null do update set state = 'running', updated = excluded.updated
            returning id
            """, static r => r.GetGuid(0), ct, Ids.New(), owner, rule, DateOnly.FromDateTime(now.UtcDateTime), now))[0];
        await db.ExecAsync("""
            insert into mail_clean_item (run_id, owner_id, account_id, gmail_id, grp, sender, target, folder)
            select $1, $2, $3, n.id, n.grp, n.sender, $7, $8 from unnest($4::text[], $5::text[], $6::text[]) as n(id, grp, sender)
            on conflict do nothing
            """, ct, run, owner, account, mails.Select(m => m.GmailId).ToArray(), mails.Select(m => m.Group).ToArray(), mails.Select(m => m.Sender).ToArray(), mails[0].Target, mails[0].Folder);
        string[] groupSenders = [.. mails.Where(m => m.Group.Length > 0).Select(m => m.Sender).Distinct()];
        if (groupSenders.Length > 0)
            await db.ExecAsync("insert into mail_rule_sender (rule_id, owner_id, sender, own, first_seen) select $1, $2, s, false, $4 from unnest($3::text[]) as s on conflict do nothing", ct, rule, owner, groupSenders, now);
    }
}
