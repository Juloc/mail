using System.Diagnostics;
using Base.Data;
using Mail.Sync;
using MailKit;

namespace Mail.Tests.Mailbox;

/// <summary>New mail at once against a real server (GreenMail has IDLE): the wait of <see cref="Mail.Data.Mailbox.MailKitServer"/>, and the watcher with the app's cache. Made-up mail only (SEC-06).</summary>
[Collection(GreenMailCollection.Name)]
public sealed class InboxPushTests(GreenMailFixture mail)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wait_says_nothing_of_the_own_reads_outlasts_the_command_limit_and_tells_of_a_delivery()
    {
        mail.RequireDocker();
        var account = mail.NextAccount();
        await mail.DeliverAsync(account, "one", "text");
        await using var server = await mail.OpenAsync(account);
        var inbox = (await server.InboxAsync(Ct))!;
        Assert.Equal("inbox", inbox.Role);
        Assert.True(inbox.Validity > 0);
        await server.HeadersBeforeAsync(inbox.Id, uint.MaxValue, 10, Ct);
        await server.HeadersAsync(inbox.Id, 0, 10, Ct);

        // longer than the 30 seconds a command may take: the wait is not cut, and reading is no change
        var since = Stopwatch.StartNew();
        Assert.False(await server.WaitForChangeAsync(inbox.Id, TimeSpan.FromSeconds(35), Ct));
        Assert.True(since.Elapsed >= TimeSpan.FromSeconds(34), "the wait ended early: " + since.Elapsed);

        var waiting = server.WaitForChangeAsync(inbox.Id, TimeSpan.FromMinutes(1), Ct);
        await Task.Delay(500, Ct);
        await mail.DeliverAsync(account, "two", "text");
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(2, (await server.HeadersAsync(inbox.Id, 0, 10, Ct)).Count);
    }

    [Fact]
    public async Task A_delivered_mail_is_in_the_cache_within_10_seconds()
    {
        mail.RequireDocker();
        var account = mail.NextAccount();
        await using var app = await RealMail.StartAsync(account.Address, mail.ImapPort);
        await using var watching = await Watching.StartAsync(app);

        await mail.DeliverAsync(account, "Arrived", "text");

        await watching.UntilAsync("select 1 from mail_header where account_id = $1 and subject = 'Arrived'", TimeSpan.FromSeconds(10), "the delivered mail");
        Assert.True(watching.Watcher.IsWell(app.Id));
    }
}

/// <summary>
/// A read or star set by another client, against Stalwart: it tells a waiting connection of it. GreenMail does not (its IDLE reports new and removed mail only; <c>flagsUpdated</c> is empty in its IdleCommand),
/// so this half of the test cannot run there.
/// </summary>
public sealed class InboxPushFlagTests(StalwartFixture server) : IClassFixture<StalwartFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_flag_set_elsewhere_and_a_mail_put_in_are_in_the_cache_within_10_seconds()
    {
        server.RequireDocker();
        var address = server.NextAddress();
        await server.AppendAsync(address, "INBOX", "Here");
        await using var app = await RealMail.StartAsync(address, server.ImapPort);
        await using var watching = await Watching.StartAsync(app);

        using (var other = await server.ConnectAsync(address))
        {
            await other.Inbox.OpenAsync(FolderAccess.ReadWrite, Ct);
            await other.Inbox.StoreAsync(0, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen | MessageFlags.Flagged), Ct);
        }
        await watching.UntilAsync("select 1 from mail_header where account_id = $1 and subject = 'Here' and seen and starred", TimeSpan.FromSeconds(10), "the flags set elsewhere");

        await server.AppendAsync(address, "INBOX", "Arrived");
        await watching.UntilAsync("select 1 from mail_header where account_id = $1 and subject = 'Arrived'", TimeSpan.FromSeconds(10), "the new mail");
        Assert.True(watching.Watcher.IsWell(app.Id));
    }
}

/// <summary>The app's watcher started on a real mailbox, past its first round and waiting; stopped at the end.</summary>
internal sealed class Watching : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RealMail _app;

    private Watching(RealMail app, InboxWatcher watcher)
    {
        _app = app;
        Watcher = watcher;
    }

    public InboxWatcher Watcher { get; }

    public static async Task<Watching> StartAsync(RealMail app)
    {
        var watching = new Watching(app, (InboxWatcher)app.H.Kit.App.Services.GetService(typeof(InboxWatcher))!);
        await watching.Watcher.StartAsync(Ct);
        await watching.UntilAsync("select 1 from mail_sync where account_id = $1 and role = 'inbox' and synced_at is not null", TimeSpan.FromSeconds(30), "the first round");
        await Task.Delay(1000, Ct);          // it waits now
        return watching;
    }

    public async Task UntilAsync(string sql, TimeSpan within, string what)
    {
        var since = Stopwatch.StartNew();
        while ((await _app.H.Data.Write.QueryAsync(sql, static r => r.GetInt32(0), Ct, _app.Id)).Count == 0)
        {
            Assert.True(since.Elapsed < within, what);
            await Task.Delay(100, Ct);
        }
    }

    public async ValueTask DisposeAsync() => await Watcher.StopAsync(Ct);
}
