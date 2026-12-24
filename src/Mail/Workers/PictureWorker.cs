using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Sync;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mail.Workers;

/// <summary>
/// The pictures fetched ahead (decision 62): every <see cref="Every"/> the mails that are due are fetched, once a day what is left over is cleaned up; beside that, so a long fetch holds nothing up, the files of
/// rows that are gone are deleted (at once when a mailbox is changed or removed). It only reads what the sync wrote down, so the inbox watcher never waits for it.
/// </summary>
public sealed class PictureWorker(PictureAhead ahead, KeptPictures kept, TimeProvider clock, ILogger<PictureWorker> log, AccountStore? store = null) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15), CleanEvery = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _changed = new(0);
    private DateTimeOffset _cleaned = DateTimeOffset.MinValue;

    /// <summary>One pass: the sweep, the daily clean-up when due, the due mails. Public for a test.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (clock.GetUtcNow() - _cleaned >= CleanEvery)
        {
            await kept.CleanAsync(ct);
            _cleaned = clock.GetUtcNow();
        }
        await ahead.RunDueAsync(ct);
        await kept.SweepAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void Wake(Guid account) => _changed.Release();
        if (store is not null) store.Changed += Wake;
        try
        {
            await Task.Yield();
            await Task.WhenAll(FetchingAsync(stoppingToken), SweepingAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* the server stops */ }
        finally { if (store is not null) store.Changed -= Wake; }
    }

    private async Task FetchingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Every, clock);
        do
        {
            try { await RunOnceAsync(ct); }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The pictures of new mail could not be fetched: {Cause}.", SyncFailure.Cause(e)); }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task SweepingAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _changed.WaitAsync(Every, ct);
            try { await kept.SweepAsync(ct); }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("Old pictures could not be removed: {Cause}.", SyncFailure.Cause(e)); }
        }
    }
}
