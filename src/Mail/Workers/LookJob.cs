using Base.Web;
using Mail.Sync;
using Mail.Tidy;

namespace Mail.Workers;

/// <summary>What a queued look-through is for.</summary>
public sealed record LookWork(Guid Owner, Guid Run);

/// <summary>The look-through on base's job queue, so it goes on after a restart. One run is safe to run twice (<see cref="LookRound"/>).</summary>
public sealed class LookJob(LookRound look, ILogger<LookJob> log) : IJobHandler
{
    public const string Name = "mail.look";

    public string Kind => Name;
    public TimeSpan Lease => TimeSpan.FromMinutes(30);
    public int MaxTries => 3;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var work = job.PayloadAs<LookWork>()!;
        try { await look.RunAsync(work.Owner, work.Run, ct); }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct))
        {
            log.LogWarning("The look-through failed: {Cause}.", SyncFailure.Cause(e));
            if (job.Tries >= MaxTries) await look.FailAsync(work.Owner, work.Run, CancellationToken.None);
            throw new InvalidOperationException("mail.look_failed");          // the queue keeps the message of what it catches: no words of a mail
        }
    }
}
