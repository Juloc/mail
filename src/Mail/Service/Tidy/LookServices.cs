using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Mail.Workers;

namespace Mail.Tidy;

/// <summary>
/// Starts a look-through for the caller: the state row and the queued job in one write, so the one exists with the other. While one runs, a second start changes nothing and answers how far it is (a run that has said nothing for
/// <see cref="Silent"/> is taken for dead).
/// </summary>
public sealed class StartTidyLook(Jobs jobs, TimeProvider clock) : Service<None, LookProgress>
{
    public static readonly TimeSpan Silent = TimeSpan.FromHours(2);

    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<LookProgress>> Run(Call<None> c)
    {
        var run = Ids.New();
        var now = clock.GetUtcNow();
        var started = await c.Tx.ExecAsync("""
            insert into mail_look (owner_id, run_id, state, started, updated) values ($1, $2, 'running', $3, $3)
            on conflict (owner_id) do update set run_id = excluded.run_id, state = 'running', step = 'reading', done = 0, total = 0, calls = 0, left_over = 0, error = null,
              started = excluded.started, updated = excluded.updated, finished = null
            where mail_look.state <> 'running' or mail_look.updated < $4
            """, c.Ct, c.UserId, run, now, now - Silent);
        if (started == 1) await jobs.QueueAsync(c.Tx, LookJob.Name, run.ToString("N"), new LookWork(c.UserId, run), ct: c.Ct);
        return (await c.Tx.QueryAsync(GroupRead.LookSql, GroupRead.Look, c.Ct, c.UserId))[0];
    }
}

/// <summary>Stops the caller's running look-through; what it judged so far stays. Nothing to stop is no error.</summary>
public sealed class StopTidyLook(TimeProvider clock) : Service<None, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        await c.Tx.ExecAsync("update mail_look set state = 'stopped', updated = $2, finished = $2 where owner_id = $1 and state = 'running'", c.Ct, c.UserId, clock.GetUtcNow());
        return new None();
    }
}

/// <summary>How far the caller's newest look-through is (<see cref="LookProgress.Never"/> before the first).</summary>
[Tool]
public sealed class ReadTidyLook : Service<None, LookProgress>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<LookProgress>> Run(Call<None> c)
    {
        var rows = await c.Sql.QueryAsync(GroupRead.LookSql, GroupRead.Look, c.Ct, c.UserId);
        return rows.Count > 0 ? rows[0] : LookProgress.Never;
    }
}
