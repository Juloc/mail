using Mail.Sync;
using Mail.Tidy;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Mail.Workers;

/// <summary>
/// The timed job of S2: every 60 minutes one <see cref="TidyRound"/> and one pass of the rules of Aufräumen (<see cref="RuleRunner.RunDueAsync"/>). At the start it only fills the menu's memory (<see cref="TidyMenu"/>); the first AI call comes with the first tick, so a restart does not ask at once.
/// <see cref="RunOnceAsync"/> is public for a test.
/// </summary>
public sealed class TidyWorker(TidyRound round, RuleRunner rules, NpgsqlDataSource db, ILogger<TidyWorker> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(60);

    public Task<TidyResult> RunOnceAsync(CancellationToken ct) => round.RunAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            try { await TidyMenu.RefreshAsync(db, stoppingToken); }
            catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The tidy menu could not be read: {Cause}.", SyncFailure.Cause(e)); }
            using var timer = new PeriodicTimer(Every);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await round.RunAsync(stoppingToken); }
                catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The tidy round failed: {Cause}.", SyncFailure.Cause(e)); }
                // the rules of Aufräumen: what has become old enough, and what could not be moved last time
                try { await rules.RunDueAsync(stoppingToken); }
                catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The hourly pass of the rules failed: {Cause}.", SyncFailure.Cause(e)); }
            }
        }
        catch (OperationCanceledException) { /* the server stops */ }
    }
}
