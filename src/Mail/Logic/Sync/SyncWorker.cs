using Mail.Data.Mailbox;
using Microsoft.Extensions.Hosting;

namespace Mail.Sync;

/// <summary>
/// The background sync (slice D): every 60 seconds, every connected account one after another, one <see cref="SyncRound"/> each. A fault of one account is logged (the kind of fault and the account's id,
/// never a subject, a sender or a text, and not the message of the server either, which may quote the mail) and does not stop the others. Without a mailbox factory in the container (the connection comes
/// with slice A) there is nothing to do and the worker only waits. <see cref="RunOnceAsync"/> is public so a test runs one pass.
/// This is the slow round: while the account's <see cref="InboxWatcher"/> reads the inbox it is left out, and an account whose password the server refused is not asked at all (DECISIONS 37).
/// </summary>
public sealed class SyncWorker(IServiceProvider services, SyncRound round, ILogger<SyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(60);

    /// <summary>One pass over every connected account; returns how many accounts were synced.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory) return 0;
        var watcher = services.GetService(typeof(InboxWatcher)) as InboxWatcher;
        var synced = 0;
        foreach (var (owner, account) in await factory.ConnectedAccountsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (watcher?.IsBlocked(account) == true) continue;
            try
            {
                await using var server = await factory.OpenAsync(owner, account, ct);
                if (server is null) continue;
                var which = watcher?.IsWell(account) == true ? SyncFolders.AllButInbox : SyncFolders.All;
                var result = await round.RunAsync(owner, account, server, ct, c => factory.OpenAsync(owner, account, c), which);
                synced++;
                // new mail is in the copy: the person's rules of Aufräumen run on it (the inbox watcher does the same for what it reads)
                if (result.Added > 0 && services.GetService(typeof(Mail.Tidy.RuleRunner)) is Mail.Tidy.RuleRunner rules) await rules.ApplyAsync(owner, account, ct);
                log.LogDebug("Synced {Account}: {Folders} folders, {Added} new, {Refreshed} updated, {Removed} removed", account, result.Folders, result.Added, result.Refreshed, result.Removed);
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct))
            {
                log.LogWarning("The sync of account {Account} failed at {Step}: {Cause}; it is tried again in a minute.", account, e is SyncFailure f ? f.Step : "open", SyncFailure.Cause(e));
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
                catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The sync pass failed: {Cause}.", SyncFailure.Cause(e)); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* the server stops */ }
    }
}
