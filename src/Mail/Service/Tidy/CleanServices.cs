using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Mail.Workers;

namespace Mail.Tidy;

// Aufräumen, step 2: the person's press (DECISIONS 65). Nothing is moved here; the run is fixed in one write and queued with it.

/// <summary>Makes a run of the chosen mails and queues it: the one way "Aufräumen" starts, from the page and from the AI's tool.</summary>
internal static class CleanStart
{
    public static Error Busy => Error.Conflict("tidy.run_busy", "A run of Aufräumen is still going. Wait for it, or stop it.");
    public static Error Nothing => Error.Conflict("tidy.run_empty", "There is nothing to tidy with this choice.");
    public static Error MoreThanShown => Error.Conflict("tidy.more_than_shown", "There is more to tidy than was shown. Nothing was moved: look at the numbers and press again.");

    public static async ValueTask<Result<RunView>> RunAsync<T>(Call<T> c, IReadOnlyList<CleanChoice> choices, Jobs jobs, CleanRound clean, TimeProvider clock)
    {
        var owner = c.UserId;
        await clean.PurgeAsync(owner, c.Ct);
        if ((await c.Tx.QueryAsync("select 1 from mail_clean_run where owner_id = $1 and rule_id is null and (state = 'running' or undo = 'running')", static r => r.GetInt32(0), c.Ct, owner)).Count > 0) return Busy;
        var now = clock.GetUtcNow();
        var run = Ids.New();
        await c.Tx.ExecAsync("insert into mail_clean_run (id, owner_id, state, created, updated) values ($1, $2, 'running', $3, $3)", c.Ct, run, owner, now);
        var total = 0;
        foreach (var choice in choices)
        {
            string[] skipSenders = [.. (choice.SkipSenders ?? []).Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0)];
            var skipMails = choice.SkipMails ?? [];
            await RememberNoAsync(c.Tx, owner, choice.Group, skipSenders, skipMails, now, c.Ct);
            var target = (await c.Tx.QueryAsync("select target, folder from mail_group_target where owner_id = $1 and grp = $2", static r => new GroupTarget(r.GetString(0), r.GetString(1)), c.Ct, owner, choice.Group)).FirstOrDefault()
                ?? Groups.DefaultTarget(choice.Group);
            string[]? senders = choice.Senders?.Select(s => s.Trim().ToLowerInvariant()).ToArray();
            var mails = choice.Mails;
            var all = senders is null && mails is null;
            total += await c.Tx.ExecAsync(GroupSql.With + """
                insert into mail_clean_item (run_id, owner_id, account_id, gmail_id, grp, sender, target, folder, copies)
                select $3, $1, i.account_id, i.gmail_id, i.grp, i.sender, $5, $6, i.copies from item i
                where i.grp = $4 and ($7 or i.sender = any($8) or (i.account_id, i.gmail_id) in (select * from unnest($9::uuid[], $10::text[])))
                on conflict do nothing
                """, c.Ct, owner, GroupSql.Cutoff(clock), run, choice.Group, target.Target, target.Folder ?? "", all, senders ?? [],
                (mails ?? []).Select(m => m.Account).ToArray(), (mails ?? []).Select(m => m.Id).ToArray());
            // what the page showed is what may go (C-33): more than that is shown first
            if (choice.Shown is { } shown && (await c.Tx.QueryAsync("select coalesce(sum(copies), 0)::int from mail_clean_item where owner_id = $1 and run_id = $2 and grp = $3", static r => r.GetInt32(0), c.Ct, owner, run, choice.Group))[0] > shown)
                return MoreThanShown;
        }
        if (total == 0) return Nothing;          // the whole write is rolled back, also a "no" of this press
        await jobs.QueueAsync(c.Tx, CleanJob.Name, CleanJob.Key(run, false), new CleanWork(owner, run, false), ct: c.Ct);
        return (await RunRead.ReadAsync(c.Tx, owner, run, now, c.Ct))!;
    }

    private static async Task RememberNoAsync(SqlTx tx, Guid owner, string group, string[] senders, IReadOnlyList<MailPick> mails, DateTimeOffset now, CancellationToken ct)
    {
        if (senders.Length > 0)
            await tx.ExecAsync("insert into mail_sort_no (id, owner_id, grp, sender, made) select gen_random_uuid(), $1, $2, s, $4 from unnest($3::text[]) as s on conflict do nothing", ct, owner, group, senders, now);
        if (mails.Count > 0)
            await tx.ExecAsync("""
                insert into mail_sort_no (id, owner_id, grp, account_id, gmail_id, made)
                select gen_random_uuid(), $1, $2, n.account_id, n.gmail_id, $5 from unnest($3::uuid[], $4::text[]) as n(account_id, gmail_id)
                join mail_account a on a.id = n.account_id and a.owner_id = $1 where n.gmail_id <> '' on conflict do nothing
                """, ct, owner, group, mails.Select(m => m.Account).ToArray(), mails.Select(m => m.Id).ToArray(), now);
    }
}

/// <summary>The reading of runs, for the services that answer them. Only the caller's rows.</summary>
internal static class RunRead
{
    private const string Sql = """
        select r.id, r.state, r.undo, r.created, r.rule_id, coalesce(i.grp, ''), coalesce(sum(i.copies), 0)::int,
               coalesce(sum(i.copies) filter (where i.state = 'waiting'), 0)::int, coalesce(sum(i.copies) filter (where i.state = 'moved'), 0)::int, coalesce(sum(i.copies) filter (where i.state = 'kept'), 0)::int,
               coalesce(sum(i.copies) filter (where i.state = 'gone'), 0)::int, coalesce(sum(i.copies) filter (where i.state = 'failed'), 0)::int, coalesce(sum(i.copies) filter (where i.state = 'restored'), 0)::int,
               coalesce(sum(i.copies) filter (where i.state = 'lost'), 0)::int, max(nullif(i.reason, ''))
        from mail_clean_run r left join mail_clean_item i on i.run_id = r.id and i.owner_id = r.owner_id
        where r.owner_id = $1 and r.id = any($2)
        group by r.id, i.grp order by r.created desc, r.id, i.grp
        """;

    private sealed record Row(Guid Id, string State, string? Undo, DateTimeOffset Created, Guid? Rule, string Group, int Total, int Waiting, int Moved, int Kept, int Gone, int Failed, int Restored, int Lost, string? Reason);

    private static Row Read(Npgsql.NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetString(5),
        r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), r.GetInt32(13), r.IsDBNull(14) ? null : r.GetString(14));

    private static List<RunView> Views(List<Row> rows, DateTimeOffset now) => rows.GroupBy(x => x.Id).Select(g =>
    {
        var first = g.First();
        var moved = g.Sum(x => x.Moved);
        var canUndo = first.Undo is null or RunState.Failed && now - first.Created < CleanRound.Keep && (moved > 0 || first.State == RunState.Running);
        return new RunView(first.Id, first.State, first.Undo, g.Sum(x => x.Total), g.Sum(x => x.Waiting), moved, g.Sum(x => x.Kept), g.Sum(x => x.Gone), g.Sum(x => x.Failed), g.Sum(x => x.Restored), g.Sum(x => x.Lost),
            canUndo, first.Created, [.. g.Where(x => x.Total > 0).Select(x => new RunGroup(x.Group, x.Total, x.Moved, x.Failed, x.Reason))], first.Rule);
    }).ToList();

    public static async ValueTask<RunView?> ReadAsync(SqlTx tx, Guid owner, Guid run, DateTimeOffset now, CancellationToken ct) =>
        Views(await tx.QueryAsync(Sql, Read, ct, owner, new[] { run }), now).FirstOrDefault();

    public static async ValueTask<List<RunView>> ManyAsync(ISqlRead sql, Guid owner, Guid[] runs, DateTimeOffset now, CancellationToken ct) =>
        Views(await sql.QueryAsync(Sql, Read, ct, owner, runs), now);
}

/// <summary>"Aufräumen": the chosen groups, senders and mails as the person left them. Answers the run, which goes on by itself.</summary>
public sealed class StartTidyRun(Jobs jobs, CleanRound clean, TimeProvider clock) : Service<CleanInput, RunView>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(CleanInput input) => input.Check();

    protected override ValueTask<Result<RunView>> Run(Call<CleanInput> c) => CleanStart.RunAsync(c, c.In.Choices, jobs, clean, clock);
}

/// <summary>Whole groups by their keys.</summary>
public sealed record CleanGroupsInput(IReadOnlyList<string> Groups)
{
    public Error? Check()
    {
        var v = new Validator();
        if (Groups is not { Count: > 0 and <= 8 }) v.Fail("groups", Validator.Required);
        else foreach (var g in Groups) v.OneOf("groups", g, Tidy.Groups.All);
        return v.Error;
    }
}

/// <summary>The AI's way to the same run: whole groups by name. The guards, the person's remembered "no" and the Undo of the whole run are those of the page.</summary>
[Tool]
public sealed class CleanGroups(Jobs jobs, CleanRound clean, TimeProvider clock) : Service<CleanGroupsInput, RunView>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(UndoCleanRun), GoesOut = false };

    protected override Error? Validate(CleanGroupsInput input) => input.Check();

    protected override ValueTask<Result<RunView>> Run(Call<CleanGroupsInput> c) => CleanStart.RunAsync(c, [.. c.In.Groups.Distinct().Select(g => new CleanChoice(g))], jobs, clean, clock);
}

/// <summary>Stops the caller's running run between two batches; what is moved stays moved and can be taken back.</summary>
public sealed class StopTidyRun(TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        await c.Tx.ExecAsync("update mail_clean_run set state = 'stopped', updated = $3, finished = $3 where owner_id = $1 and id = $2 and state = 'running'", c.Ct, c.UserId, c.In, clock.GetUtcNow());
        return new None();
    }
}

/// <summary>"Rückgängig" for a whole run, as a job: it stops the run if it still goes, and brings back what was moved. Only the caller's own run of the last 30 days.</summary>
[Tool]
public sealed class UndoCleanRun(Jobs jobs, TimeProvider clock) : Service<Guid, RunView>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<RunView>> Run(Call<Guid> c)
    {
        var now = clock.GetUtcNow();
        var changed = await c.Tx.ExecAsync("""
            update mail_clean_run set undo = 'running', state = case when state = 'running' then 'stopped' else state end, updated = $3
            where owner_id = $1 and id = $2 and created > $4 and (undo is null or undo = 'failed')
            """, c.Ct, c.UserId, c.In, now, now - CleanRound.Keep);
        if (changed == 0) return Error.NotFound("tidy.run_not_found", "There is nothing to take back (any more).");
        await jobs.QueueAsync(c.Tx, CleanJob.Name, CleanJob.Key(c.In, true), new CleanWork(c.UserId, c.In, true), ct: c.Ct);
        return (await RunRead.ReadAsync(c.Tx, c.UserId, c.In, now, c.Ct))!;
    }
}

/// <summary>One run of the caller: the named one, or the newest started by hand.</summary>
[Tool]
public sealed class ReadTidyRun(TimeProvider clock) : Service<RunQuery, RunView>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<RunView>> Run(Call<RunQuery> c)
    {
        var id = c.In.Id is { } named ? [named]
            : (await c.Sql.QueryAsync("select id from mail_clean_run where owner_id = $1 and rule_id is null order by created desc limit 1", static r => r.GetGuid(0), c.Ct, c.UserId)).ToArray();
        var found = await RunRead.ManyAsync(c.Sql, c.UserId, id, clock.GetUtcNow(), c.Ct);
        return found.Count > 0 ? found[0] : Error.NotFound("tidy.run_not_found", "There is no such run.");
    }
}

/// <summary>The caller's runs of the last 30 days, the rules' too, newest first.</summary>
public sealed class ReadTidyRuns(TimeProvider clock) : Service<None, RunsView>
{
    public const int Most = 100;

    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<RunsView>> Run(Call<None> c)
    {
        var now = clock.GetUtcNow();
        var ids = await c.Sql.QueryAsync($"select id from mail_clean_run where owner_id = $1 and created > $2 order by created desc limit {Most}", static r => r.GetGuid(0), c.Ct, c.UserId, now - CleanRound.Keep);
        return new RunsView(await RunRead.ManyAsync(c.Sql, c.UserId, [.. ids], now, c.Ct));
    }
}
