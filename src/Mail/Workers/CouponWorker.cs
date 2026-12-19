using Mail.Coupons;
using Mail.Sync;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Mail.Workers;

/// <summary>
/// The timed job of S3: every 60 minutes one <see cref="CouponRound"/> and then the daily step <see cref="CouponExpiry"/>. At the start it only fills the menu's memory (<see cref="CouponMenu"/>); the first AI call comes with the first tick,
/// so a restart does not ask at once. <see cref="RunOnceAsync"/> is public for a test.
/// </summary>
public sealed class CouponWorker(CouponRound round, CouponExpiry expiry, NpgsqlDataSource db, ILogger<CouponWorker> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(60);

    public async Task<CouponResult> RunOnceAsync(CancellationToken ct)
    {
        var result = await round.RunAsync(ct);
        await expiry.RunAsync(ct);
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            try { await CouponMenu.RefreshAsync(db, stoppingToken); }
            catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The coupon menu could not be read: {Cause}.", SyncFailure.Cause(e)); }
            using var timer = new PeriodicTimer(Every);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The coupon round failed: {Cause}.", SyncFailure.Cause(e)); }
            }
        }
        catch (OperationCanceledException) { /* the server stops */ }
    }
}
