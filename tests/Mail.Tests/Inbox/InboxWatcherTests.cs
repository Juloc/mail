using System.Diagnostics;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Sync;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Mail.Tests.Inbox;

/// <summary>New mail at once (DECISIONS 37): the inbox watcher against the in-memory mailbox, with a clock the test moves. Made-up mail only (SEC-06).</summary>
public sealed class InboxWatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public required AppKit Kit { get; init; }
        public FakeClock Clock { get; } = new();
        public WatchedMailboxes Boxes { get; private set; } = null!;
        public ServiceProvider Services { get; private set; } = null!;
        public InboxWatcher Watcher { get; private set; } = null!;
        public SyncRound Round => Kit.App.Services.GetRequiredService<SyncRound>();

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig { Kit = await AppKit.StartAsync(background: false) };
            rig.Boxes = new WatchedMailboxes(rig.Clock);
            rig.Services = new ServiceCollection()
                .AddSingleton<IMailServerFactory>(rig.Boxes)
                .AddSingleton(rig.Kit.App.Services.GetRequiredService<AccountStore>())
                .AddSingleton(_ => rig.Watcher)
                .BuildServiceProvider();
            rig.Watcher = new InboxWatcher(rig.Services, rig.Round, rig.Clock, NullLogger<InboxWatcher>.Instance);
            return rig;
        }

        /// <summary>A person with an account and a mailbox of its own with one mail in the inbox.</summary>
        public async Task<(Guid Owner, Guid Account, WatchedMailboxes.Box Box)> AccountAsync(string name = "Anna Test")
        {
            var (owner, _) = await Kit.AddPersonAsync(name, "member");
            var account = await Kit.AddAccountAsync(owner, name.Replace(' ', '.').ToLowerInvariant() + "@example.com", "Privat");
            var box = Boxes.Add(owner, account.Id);
            box.Server.Add("INBOX", "Ben <ben@example.com>", "Old", "text");
            return (owner, account.Id, box);
        }

        public Task<List<string>> SubjectsAsync(Guid account) =>
            Kit.App.Services.GetRequiredService<NpgsqlDataSource>().QueryAsync("select subject from mail_header where account_id = $1 and folder_id = 'INBOX' order by uid", static r => r.GetString(0), Ct, account);

        public async ValueTask DisposeAsync()
        {
            await Watcher.StopAsync(Ct);
            await Services.DisposeAsync();
            await Kit.DisposeAsync();
        }
    }

    /// <summary>Waits for something the watcher does on its own threads; fails after ten seconds.</summary>
    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var since = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(since.Elapsed < TimeSpan.FromSeconds(10), "never happened: " + what);
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Gives the watcher a moment in which it must NOT do anything.</summary>
    private static Task QuietAsync() => Task.Delay(200, Ct);

    private static async Task SettleAsync(Rig rig)
    {
        await UntilAsync(() => rig.Clock.Waits(InboxWatcher.Settle) == 1, "the pause after a change");
        rig.Clock.Advance(InboxWatcher.Settle);
    }

    [Fact]
    public async Task A_change_leads_to_one_round_and_the_new_mail_is_in_the_cache()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the first round and the wait");
        Assert.Equal(1, box.Rounds);
        Assert.True(rig.Watcher.IsWell(account));

        box.Server.Add("INBOX", "Cleo <cleo@example.com>", "New", "text");
        box.Server.RaiseChange();
        await SettleAsync(rig);
        await UntilAsync(() => box.Rounds == 2 && box.Server.Waiting == 1, "the round after the change");

        Assert.Equal(["Old", "New"], await rig.SubjectsAsync(account));
        Assert.Equal(1, box.Opens);                                          // one connection, kept
    }

    [Fact]
    public async Task Three_changes_at_once_lead_to_one_or_two_rounds()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the first wait");

        foreach (var subject in new[] { "A", "B", "C" }) box.Server.Add("INBOX", "Cleo <cleo@example.com>", subject, "text");
        box.Server.RaiseChange();
        await UntilAsync(() => rig.Clock.Waits(InboxWatcher.Settle) == 1, "the pause after the first change");
        box.Server.RaiseChange();                                            // two more while the watcher pauses
        box.Server.RaiseChange();
        rig.Clock.Advance(InboxWatcher.Settle);
        // the fake still tells of them after the first round: one more round takes both
        await UntilAsync(() => box.Rounds == 2 && rig.Clock.Waits(InboxWatcher.Settle) == 1, "the pause after the others");
        rig.Clock.Advance(InboxWatcher.Settle);
        await UntilAsync(() => box.Rounds == 3 && box.Server.Waiting == 1, "the second round");
        await QuietAsync();

        Assert.Equal(3, box.Rounds);                                         // two rounds for three changes
        Assert.Equal(["Old", "A", "B", "C"], await rig.SubjectsAsync(account));
    }

    [Fact]
    public async Task Without_IDLE_the_inbox_is_read_once_a_minute()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        box.Server.NoIdle = true;
        await rig.Watcher.StartAsync(Ct);

        for (var round = 1; round <= 3; round++)
        {
            await UntilAsync(() => box.Rounds == round && rig.Clock.Waits(InboxWatcher.Poll) == 2, "round " + round);          // two waits of a minute: this one and the look at the accounts
            Assert.True(rig.Watcher.IsWell(account));
            rig.Clock.Advance(InboxWatcher.Poll - TimeSpan.FromSeconds(1));
            await QuietAsync();
            Assert.Equal(round, box.Rounds);
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await UntilAsync(() => box.Rounds == 4, "the fourth round");
        Assert.Equal(1, box.Opens);
    }

    [Fact]
    public async Task A_dead_connection_is_closed_and_opened_again_after_a_short_pause()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the first wait");

        box.Server.DropConnection();
        await UntilAsync(() => rig.Clock.Waits(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5)) == 1, "the pause before the next try");
        Assert.False(rig.Watcher.IsWell(account));
        Assert.Equal(0, box.Open);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));

        await UntilAsync(() => box.Opens == 2 && box.Server.Waiting == 1, "the new connection");
        Assert.Equal(1, box.Open);
        Assert.True(rig.Watcher.IsWell(account));
    }

    [Fact]
    public async Task IDLE_that_keeps_breaking_gives_way_to_a_round_a_minute()
    {
        await using var rig = await Rig.StartAsync();
        var (_, _, box) = await rig.AccountAsync();
        box.Server.BreakWaits = true;
        await rig.Watcher.StartAsync(Ct);

        foreach (var (opens, seconds) in new[] { (1, 5), (2, 10), (3, 20) })
        {
            await UntilAsync(() => box.Opens == opens && box.Open == 0 && rig.Clock.Waits(TimeSpan.FromSeconds(seconds * 0.8), TimeSpan.FromSeconds(seconds)) == 1, "pause " + opens);
            rig.Clock.Advance(TimeSpan.FromSeconds(seconds));
        }
        for (var round = 4; round <= 5; round++)
        {
            await UntilAsync(() => box.Rounds == round && rig.Clock.Waits(InboxWatcher.Poll) == 2, "round " + round);
            rig.Clock.Advance(InboxWatcher.Poll);
        }
        await UntilAsync(() => box.Rounds == 6, "the sixth round");
        Assert.Equal(4, box.Opens);                                          // the fourth connection stays
    }

    [Fact]
    public async Task A_wrong_password_is_tried_again_only_after_15_minutes_or_a_change_of_the_account()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        box.Fail = new MailServerException("mail.auth_failed", "The mail server did not accept the address or the app password.");
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Tries == 1 && rig.Clock.Waits(InboxWatcher.Refused) == 1, "the refused try");
        Assert.True(rig.Watcher.IsBlocked(account));

        // neither the watcher nor the slow round asks before the time is over
        rig.Clock.Advance(InboxWatcher.Refused - TimeSpan.FromSeconds(1));
        await new SyncWorker(rig.Services, rig.Round, NullLogger<SyncWorker>.Instance).RunOnceAsync(Ct);
        await QuietAsync();
        Assert.Equal(1, box.Tries);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(() => box.Tries == 2 && rig.Clock.Waits(InboxWatcher.Refused) == 1, "the try after 15 minutes");

        // the person saves the password anew
        box.Fail = null;
        rig.Watcher.Changed(account);
        await UntilAsync(() => box.Tries == 3 && box.Server.Waiting == 1, "the try after the change");
        Assert.False(rig.Watcher.IsBlocked(account));
        Assert.True(rig.Watcher.IsWell(account));
    }

    [Fact]
    public async Task A_mailbox_that_does_not_answer_does_not_hold_up_another()
    {
        await using var rig = await Rig.StartAsync();
        var (_, _, stuck) = await rig.AccountAsync("Anna Test");
        var (_, account, box) = await rig.AccountAsync("Bert Test");
        stuck.Hang = true;
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the wait of the other mailbox");

        box.Server.Add("INBOX", "Cleo <cleo@example.com>", "New", "text");
        box.Server.RaiseChange();
        await SettleAsync(rig);
        await UntilAsync(() => box.Rounds == 2 && box.Server.Waiting == 1, "the round after the change");
        Assert.Equal(["Old", "New"], await rig.SubjectsAsync(account));
        Assert.Equal(1, stuck.Tries);
    }

    [Fact]
    public async Task A_removed_accounts_connection_is_closed_and_the_store_says_so_at_once()
    {
        await using var rig = await Rig.StartAsync();
        var (owner, account, box) = await rig.AccountAsync();
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the first wait");

        rig.Boxes.Remove(account);
        // no time passes: the store's own signal of the removal ends the watcher
        Assert.True(await rig.Kit.App.Services.GetRequiredService<AccountStore>().DeleteAsync(owner, account, Ct));

        await UntilAsync(() => box.Open == 0, "the closed connection");
        Assert.False(rig.Watcher.IsWell(account));
        Assert.Equal(1, box.Opens);
    }

    [Fact]
    public async Task A_new_account_is_watched_at_the_next_look()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => rig.Clock.Waits(InboxWatcher.Every) == 1, "the first look");

        var (_, _, box) = await rig.AccountAsync();

        // one look goes by (the store's signal may have looked before the fake knew the mailbox). The clock is moved once only: the watcher gives a connect and a round five minutes of this clock,
        // so a test that moved it on and on while waiting would end a slow round itself, and the watcher would open a second connection
        await UntilAsync(() => rig.Clock.Waits(InboxWatcher.Every) == 1, "the wait for the next look");
        rig.Clock.Advance(InboxWatcher.Every);
        await UntilAsync(() => box.Server.Waiting == 1, "the watcher of the new account");
        Assert.Equal(1, box.Opens);
    }

    [Fact]
    public async Task The_slow_round_leaves_the_inbox_out_only_while_the_watcher_is_well()
    {
        await using var rig = await Rig.StartAsync();
        var (_, account, box) = await rig.AccountAsync();
        box.Server.Add("Familie", "Ben <ben@example.com>", "Family", "text");
        var slow = new SyncWorker(rig.Services, rig.Round, NullLogger<SyncWorker>.Instance);
        await rig.Watcher.StartAsync(Ct);
        await UntilAsync(() => box.Server.Waiting == 1, "the first wait");

        async Task<WatchedMailboxes.Connection> SlowRoundAsync()
        {
            Assert.Equal(1, await slow.RunOnceAsync(Ct));
            lock (box.Connections) return box.Connections[^1];
        }

        var skipping = await SlowRoundAsync();
        Assert.Equal(0, skipping.Asked("headers:INBOX"));
        Assert.True(skipping.Asked("headers:Familie") > 0);
        Assert.True(skipping.Closed);

        box.Server.FailingFolders.Add("INBOX");                             // the watcher's next round fails
        box.Server.RaiseChange();
        await SettleAsync(rig);
        await UntilAsync(() => !rig.Watcher.IsWell(account) && box.Open == 0, "the watcher not being well");

        var reading = await SlowRoundAsync();
        Assert.True(reading.Asked("headers:INBOX") > 0);
    }

    [Fact]
    public async Task Two_rounds_never_write_the_inbox_of_one_account_at_the_same_time()
    {
        await using var rig = await Rig.StartAsync();
        var (owner, account, box) = await rig.AccountAsync();
        var hold = box.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var first = (await rig.Boxes.OpenAsync(owner, account, Ct))!;
        await using var second = (await rig.Boxes.OpenAsync(owner, account, Ct))!;

        var one = rig.Round.RunAsync(owner, account, first, Ct, which: SyncFolders.Inbox);
        await UntilAsync(() => ((WatchedMailboxes.Connection)first).Asked("headers:INBOX") == 1, "the first round inside the folder");
        var two = rig.Round.RunAsync(owner, account, second, Ct, which: SyncFolders.Inbox);
        await QuietAsync();
        Assert.Equal(0, ((WatchedMailboxes.Connection)second).Asked("headers:INBOX"));
        Assert.False(two.IsCompleted);

        box.Hold = null;
        hold.SetResult();
        Assert.Equal(1, (await one).Added);
        Assert.Equal(0, (await two).Added);
        Assert.Equal("INBOX", (await two).Inbox);
    }

    [Fact]
    public async Task The_app_hosts_the_watcher_and_stops_cleanly_while_it_waits()
    {
        var boxes = new WatchedMailboxes(new FakeClock());
        await using var kit = await AppKit.StartAsync(background: false, services: s => s.AddSingleton<IMailServerFactory>(boxes), watcher: true);
        var watcher = Assert.Single(kit.App.Services.GetServices<IHostedService>().OfType<InboxWatcher>());
        var (owner, _) = await kit.AddPersonAsync("Anna Test", "member");
        var account = await kit.AddAccountAsync(owner);
        var box = boxes.Add(owner, account.Id);
        watcher.Changed(account.Id);
        await UntilAsync(() => box.Server.Waiting == 1, "the first wait");

        await kit.App.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(watcher.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Equal(0, box.Open);
        Assert.Equal(0, box.Server.Waiting);
        Assert.False(watcher.IsWell(account.Id));
    }
}
