using Mail.Data.Mailbox;
using Microsoft.Extensions.Hosting;

namespace Mail.Sync;

/// <summary>
/// The background sync (slice D): every 60 seconds, the people who have a mailbox connected one after another, one <see cref="SyncRound"/> each. A fault of one person is logged (the kind of fault and the person's id,
/// never a subject, a sender or a text, and not the message of the server either, which may quote the mail) and does not stop the others. Without a mailbox factory in the container (the connection comes
/// with slice A) there is nothing to do and the worker only waits. <see cref="RunOnceAsync"/> is public so a test runs one pass.
/// </summary>
public sealed class SyncWorker(IServiceProvider services, SyncRound round, ILogger<SyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(60);

    /// <summary>One pass over everybody who is connected; returns how many people were synced.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory) return 0;
        var synced = 0;
        foreach (var owner in await factory.ConnectedOwnersAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var server = await factory.OpenAsync(owner, ct);
                if (server is null) continue;
                var result = await round.RunAsync(owner, server, ct);
                synced++;
                log.LogDebug("Synced {Owner}: {Folders} folders, {Added} new, {Refreshed} updated, {Removed} removed", owner, result.Folders, result.Added, result.Refreshed, result.Removed);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning("The sync of {Owner} failed ({Kind}); it is tried again in a minute.", owner, e.GetType().Name);
            }
        }
        return synced;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            using var timer = new PeriodicTimer(Every);
            do
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("The sync pass failed ({Kind}).", e.GetType().Name); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* the server stops */ }
    }
}
