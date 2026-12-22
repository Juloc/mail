using System.Diagnostics;
using Base.Data;
using Mail.Sync;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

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
    public async Task A_delivered_mail_and_a_flag_set_elsewhere_are_in_the_cache_within_10_seconds()
    {
        mail.RequireDocker();
        var account = mail.NextAccount();
        await using var app = await RealMail.StartAsync(account.Address, mail.ImapPort);
        var watcher = app.H.Kit.App.Services.GetService(typeof(InboxWatcher)) as InboxWatcher;
        Assert.NotNull(watcher);
        await watcher.StartAsync(Ct);
        try
        {
            async Task<bool> HasAsync(string sql) => (await app.H.Data.Write.QueryAsync(sql, static r => r.GetInt32(0), Ct, app.Id)).Count > 0;
            async Task UntilAsync(string sql, TimeSpan within, string what)
            {
                var since = Stopwatch.StartNew();
                while (!await HasAsync(sql))
                {
                    Assert.True(since.Elapsed < within, what);
                    await Task.Delay(100, Ct);
                }
            }

            await UntilAsync("select 1 from mail_sync where account_id = $1 and role = 'inbox' and synced_at is not null", TimeSpan.FromSeconds(30), "the first round");
            await Task.Delay(1000, Ct);          // the watcher waits now

            await mail.DeliverAsync(account, "Arrived", "text");
            await UntilAsync("select 1 from mail_header where account_id = $1 and subject = 'Arrived'", TimeSpan.FromSeconds(10), "the delivered mail");

            using (var other = new ImapClient { ServerCertificateValidationCallback = GreenMailFixture.AcceptAll })
            {
                await other.ConnectAsync("127.0.0.1", mail.ImapPort, SecureSocketOptions.SslOnConnect, Ct);
                await other.AuthenticateAsync(account.Address, GreenMailFixture.Password, Ct);
                await other.Inbox.OpenAsync(FolderAccess.ReadWrite, Ct);
                await other.Inbox.StoreAsync(0, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen | MessageFlags.Flagged), Ct);
                await other.DisconnectAsync(true, Ct);
            }
            await UntilAsync("select 1 from mail_header where account_id = $1 and subject = 'Arrived' and seen and starred", TimeSpan.FromSeconds(10), "the flags set elsewhere");
            Assert.True(watcher.IsWell(app.Id));
        }
        finally { await watcher.StopAsync(Ct); }
    }
}
