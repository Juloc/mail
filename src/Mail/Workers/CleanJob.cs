using Base.Data;
using Base.Web;
using Mail.Sync;
using Mail.Tidy;
using Npgsql;

namespace Mail.Workers;

/// <summary>What a queued run of Aufräumen is for: moving, or taking it back.</summary>
public sealed record CleanWork(Guid Owner, Guid Run, bool Undo);

/// <summary>
/// The moves of a run on base's job queue, so they go on after a restart. It works for at most <see cref="Slice"/> and then puts itself off, so a very large run is never cut off by the queue's limit and other jobs get a turn.
/// </summary>
public sealed class CleanJob(CleanRound clean, NpgsqlDataSource db, TimeProvider clock, ILogger<CleanJob> log) : IJobHandler
{
    public const string Name = "mail.clean";
    public static readonly TimeSpan Slice = TimeSpan.FromMinutes(10);

    public string Kind => Name;
    public TimeSpan Lease => TimeSpan.FromMinutes(30);
    public int MaxTries => 5;

    public static string Key(Guid run, bool undo) => (undo ? "u" : "") + run.ToString("N");

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var work = job.PayloadAs<CleanWork>()!;
        var until = clock.GetUtcNow() + Slice;
        var late = false;
        var current = work.Undo
            ? "select 1 from mail_clean_run where owner_id = $1 and id = $2 and undo = 'running'"
            : "select 1 from mail_clean_run where owner_id = $1 and id = $2 and state = 'running' and undo is null";

        async Task<bool> GoOn()
        {
            if (clock.GetUtcNow() >= until) { late = true; return false; }
            return (await db.QueryAsync(current, static r => r.GetInt32(0), ct, work.Owner, work.Run)).Count == 1;
        }

        var sql = work.Undo
            ? "update mail_clean_run set undo = $3, updated = $4, finished = $4 where owner_id = $1 and id = $2 and undo = 'running'"
            : "update mail_clean_run set state = $3, updated = $4, finished = $4 where owner_id = $1 and id = $2 and state = 'running'";
        try
        {
            var finished = work.Undo ? await clean.UndoAsync(work.Owner, work.Run, GoOn, ct) : await clean.MoveAsync(work.Owner, work.Run, GoOn, ct);
            if (finished) await db.ExecAsync(sql, ct, work.Owner, work.Run, RunState.Done, clock.GetUtcNow());
        }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct))
        {
            log.LogWarning("A run of Aufräumen failed: {Cause}.", SyncFailure.Cause(e));
            if (job.Tries >= MaxTries) await db.ExecAsync(sql, CancellationToken.None, work.Owner, work.Run, RunState.Failed, clock.GetUtcNow());
            throw new InvalidOperationException("mail.clean_failed");          // the queue keeps the message of what it catches: no words of a mail
        }
        if (late) throw new JobLaterException(clock.GetUtcNow() + JobLaterException.Shortest);
    }
}
