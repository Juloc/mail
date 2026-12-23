using System.Collections.Concurrent;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Hosting;

namespace Mail.Sync;

/// <summary>
/// New mail at once (DECISIONS 37): per connected account one task with one IMAP connection of its own, which does the round for the inbox, waits until the server tells of a change (IDLE), and does the round again.
/// A server without IDLE, or one whose IDLE keeps breaking, is asked once a minute instead. A lost connection is opened again after a pause that grows from a few seconds to 5 minutes; a refused password or a
/// switched-off IMAP is tried again after 15 minutes or as soon as the account changes. No account waits for another. While an account's inbox is read here (<see cref="IsWell"/>), the slow round
/// (<see cref="SyncWorker"/>) leaves it out. The log names the account's id and the kind of a fault only, never an address, a subject or the server's words. Waits go by <paramref name="clock"/>.
/// </summary>
public sealed class InboxWatcher(IServiceProvider services, SyncRound round, TimeProvider clock, ILogger<InboxWatcher> log) : BackgroundService
{
    /// <summary>How often the set of accounts is looked at again (a change in the settings is seen at once).</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>One wait for the server; after it the inbox is read once more in case a change was not told.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(9);
    /// <summary>The wait without IDLE, and while the inbox still has older mail to fetch.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);
    /// <summary>After a change: what arrives within this time goes into the same round.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    /// <summary>After a refused password or a switched-off IMAP, unless the account changes.</summary>
    public static readonly TimeSpan Refused = TimeSpan.FromMinutes(15);
    /// <summary>How long IDLE is left alone after it broke <see cref="Breaks"/> times in a row.</summary>
    public static readonly TimeSpan IdleAgain = TimeSpan.FromMinutes(30);
    /// <summary>A connect or a round that takes longer counts as a lost connection.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);
    private const int Breaks = 3;
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(5);

    private sealed class Watch
    {
        public CancellationTokenSource Stop { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public volatile bool Well;
        public volatile bool Blocked;
    }

    private readonly ConcurrentDictionary<Guid, Watch> _watches = new();
    private readonly ConcurrentDictionary<Guid, bool> _stale = new();
    private readonly SemaphoreSlim _look = new(0);

    /// <summary>True while the account's inbox is read here: the last round worked and the connection has not failed since.</summary>
    public bool IsWell(Guid account) => _watches.TryGetValue(account, out var w) && w.Well;

    /// <summary>True when the server refused the account's password or IMAP is off: nothing else asks the server for it either.</summary>
    public bool IsBlocked(Guid account) => _watches.TryGetValue(account, out var w) && w.Blocked;

    /// <summary>The account was added, changed or removed: its watcher is made anew (or ended) at once.</summary>
    public void Changed(Guid account)
    {
        _stale[account] = true;
        _look.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory) return;
        var store = services.GetService(typeof(AccountStore)) as AccountStore;
        if (store is not null) store.Changed += Changed;
        var ending = new List<Task>();
        try
        {
            await Task.Yield();
            while (!stoppingToken.IsCancellationRequested)
            {
                while (_look.Wait(0)) { }          // everything signalled so far is seen by this look
                try { await LookAsync(factory, ending, stoppingToken); }
                catch (Exception e) when (!SyncFailure.IsStop(e, stoppingToken)) { log.LogWarning("The mailboxes to watch could not be read: {Cause}.", SyncFailure.Cause(e)); }
                using var next = new CancellationTokenSource(Every, clock);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, next.Token);
                try { await _look.WaitAsync(either.Token); }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { /* the server stops */ }
        finally
        {
            if (store is not null) store.Changed -= Changed;
            foreach (var w in _watches.Values) await w.Stop.CancelAsync();
            await Task.WhenAll([.. ending, .. _watches.Values.Select(w => w.Task)]);
            _watches.Clear();
        }
    }

    /// <summary>Starts a watcher for every new account, ends the one of a removed account, and makes anew the one of a changed account. It never waits for a watcher.</summary>
    private async Task LookAsync(IMailServerFactory factory, List<Task> ending, CancellationToken ct)
    {
        var stale = _stale.Keys.Where(k => _stale.TryRemove(k, out _)).ToHashSet();
        var accounts = await factory.ConnectedAccountsAsync(ct);
        ending.RemoveAll(t => t.IsCompleted);
        foreach (var (id, watch) in _watches)
        {
            if (accounts.Any(a => a.AccountId == id) || !_watches.TryRemove(id, out _)) continue;
            await watch.Stop.CancelAsync();
            ending.Add(watch.Task);
        }
        foreach (var account in accounts)
        {
            var before = Task.CompletedTask;
            if (_watches.TryGetValue(account.AccountId, out var old))
            {
                if (!old.Task.IsCompleted && !stale.Contains(account.AccountId)) continue;
                await old.Stop.CancelAsync();
                before = old.Task;          // the new one opens only after the old connection is closed
            }
            var watch = new Watch();
            watch.Task = Task.Run(() => WatchAsync(before, account, watch, factory), CancellationToken.None);
            _watches[account.AccountId] = watch;
        }
    }

    /// <summary>The watcher of one account until it is ended. It does not throw.</summary>
    private async Task WatchAsync(Task before, AccountRef account, Watch watch, IMailServerFactory factory)
    {
        var (owner, id) = account;
        var ct = watch.Stop.Token;
        await before;
        if (ct.IsCancellationRequested) return;
        log.LogInformation("The inbox watcher of account {Account} starts.", id);
        int faults = 0, breaks = 0;
        var idleFrom = DateTimeOffset.MinValue;
        string? said = null;
        void FallBack(string cause)
        {
            if (said != cause) log.LogInformation("The inbox watcher of account {Account} falls back: {Cause}.", id, cause);
            said = cause;
        }
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var waiting = false;
                TimeSpan pause;
                try
                {
                    await using var server = await LimitedAsync(c => factory.OpenAsync(owner, id, c), ct);
                    if (server is null) return;          // no such account (any more)
                    var told = false;
                    var empty = 0;
                    while (true)
                    {
                        var result = await LimitedAsync(c => round.RunAsync(owner, id, server, c, which: SyncFolders.Inbox), ct);
                        if (result.Inbox is not { } inbox || result.Failed > 0 || result.Skipped > 0) break;          // the round logged why
                        watch.Well = true;
                        watch.Blocked = false;
                        // new mail is in the copy: the person's rules of Aufräumen run on it right away
                        if (result.Added > 0 && services.GetService(typeof(Mail.Tidy.RuleRunner)) is Mail.Tidy.RuleRunner rules) await rules.ApplyAsync(owner, id, ct);
                        empty = told && !result.Changed ? empty + 1 : 0;
                        told = false;
                        var poll = clock.GetUtcNow() < idleFrom;
                        if (!poll)
                        {
                            waiting = true;
                            try
                            {
                                told = await server.WaitForChangeAsync(inbox, result.Backfilling ? Poll : MaxWait, ct);
                                faults = breaks = 0;
                                said = null;
                            }
                            catch (MailServerException e) when (e.Code == "mail.idle_unsupported")
                            {
                                FallBack("no IDLE, a round a minute");
                                idleFrom = DateTimeOffset.MaxValue;
                                poll = true;
                            }
                            waiting = false;
                        }
                        if (poll)
                        {
                            faults = 0;
                            await Task.Delay(Poll, clock, ct);
                        }
                        // a server that keeps telling of changes that are none is not asked in a tight loop
                        else if (told) await Task.Delay(Settle * Math.Pow(2, Math.Clamp(empty - 2, 0, 5)), clock, ct);
                    }
                    watch.Well = false;
                    FallBack("the inbox could not be read");
                    pause = Pause(++faults);
                }
                catch (Exception) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    watch.Well = false;
                    var refused = e is MailServerException { Code: "mail.auth_failed" or "mail.imap_disabled" or "mail.secret_unreadable" };
                    watch.Blocked = refused;
                    pause = refused ? Refused : Pause(++faults);
                    FallBack(SyncFailure.Cause(e));
                    if (waiting && ++breaks >= Breaks)
                    {
                        FallBack("IDLE keeps breaking, a round a minute");
                        idleFrom = clock.GetUtcNow() + IdleAgain;
                        breaks = 0;
                    }
                }
                await Task.Delay(pause, clock, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* ended */ }
        finally
        {
            watch.Well = false;
            log.LogInformation("The inbox watcher of account {Account} stops.", id);
        }
    }

    /// <summary>The pause after a fault: 5 seconds, doubling up to 5 minutes, up to a fifth shorter by chance so that many accounts do not come back at the same moment.</summary>
    private static TimeSpan Pause(int faults) =>
        TimeSpan.FromSeconds(Math.Min(LongestPause.TotalSeconds, 5 * Math.Pow(2, Math.Clamp(faults - 1, 0, 6)))) * (1 - 0.2 * Random.Shared.NextDouble());

    private async Task<T> LimitedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(Limit, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        return await work(either.Token);
    }
}
