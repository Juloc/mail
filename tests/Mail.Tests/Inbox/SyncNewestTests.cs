using Mail.Data.Mailbox;
using Mail.Sync;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Tests.Inbox;

/// <summary>The sync starts at the newest mail and goes back; a folder that fails does not stop the others; a canceled connect does not stop the worker. Made-up mail only (SEC-06).</summary>
public sealed partial class InboxTests
{
    private static void Fill(FakeMailServer server, string folder, int count)
    {
        for (var i = 1; i <= count; i++) server.Add(folder, "Ben <ben@example.com>", "Mail " + i, "text");
    }

    private static async Task<(long Low, long High, bool Complete, int Rows)> StateAsync(AppKit kit, Guid owner, string folder)
    {
        var s = (await RowsAsync(kit, "select low_uid, last_uid, complete from mail_sync where owner_id = $1 and folder_id = $2", r => (r.IsDBNull(0) ? 0L : r.GetInt64(0), r.GetInt64(1), r.GetBoolean(2)), owner, folder))[0];
        var n = (await RowsAsync(kit, "select count(*)::int from mail_header where owner_id = $1 and folder_id = $2", r => r.GetInt32(0), owner, folder))[0];
        return (s.Item1, s.Item2, s.Item3, n);
    }

    [Fact]
    public async Task A_fresh_folder_takes_its_newest_mails_first_and_then_goes_back_until_complete()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 1200);

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((701L, 1200L, false, 500), await StateAsync(kit, a.Id, "INBOX"));

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((201L, 1200L, false, 1000), await StateAsync(kit, a.Id, "INBOX"));

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((1L, 1200L, true, 1200), await StateAsync(kit, a.Id, "INBOX"));

        var again = await RoundAsync(kit, boxes, a.Id);                                            // complete: backfill has stopped
        Assert.Equal(0, again.Added);
        Assert.Equal(1200, (await StateAsync(kit, a.Id, "INBOX")).Rows);
    }

    [Fact]
    public async Task New_mail_during_the_backfill_is_fetched_first()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 1200);
        await RoundAsync(kit, boxes, a.Id);

        Fill(server, "INBOX", 3);
        var round = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(503, round.Added);                                                            // the three new ones and one batch back
        var state = await StateAsync(kit, a.Id, "INBOX");
        Assert.Equal(1203L, state.High);
        Assert.Equal(201L, state.Low);
        Assert.Equal(1003, state.Rows);
    }

    [Fact]
    public async Task A_folder_that_fails_does_not_stop_the_others()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "Familie", 2);
        Fill(server, "INBOX", 3);
        server.FailingFolders.Add("Familie");

        var round = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(1, round.Failed);
        Assert.Equal(3, (await StateAsync(kit, a.Id, "INBOX")).Rows);
        Assert.Equal(0, (await StateAsync(kit, a.Id, "Familie")).Rows);

        server.FailingFolders.Clear();
        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(2, (await StateAsync(kit, a.Id, "Familie")).Rows);
    }

    [Fact]
    public void The_cause_of_a_failure_names_the_code_and_kinds_but_no_message()
    {
        var e = new MailServerException("mail.failed", "The mail server answered with an error.", new InvalidOperationException("secret words of the server"));
        var cause = SyncFailure.Cause(new SyncFailure("backfill", e));
        Assert.Contains("mail.failed", cause);
        Assert.Contains("InvalidOperationException", cause);
        Assert.DoesNotContain("secret", cause);
        Assert.StartsWith("canceled", SyncFailure.Cause(new OperationCanceledException("secret")));
    }

    private sealed class CancelingFactory(Guid badAccount, IMailServerFactory inner) : IMailServerFactory
    {
        public Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
            accountId == badAccount ? throw new OperationCanceledException("the limit of the connect") : inner.OpenAsync(ownerId, accountId, ct);

        public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => inner.ConnectedAccountsAsync(ct);
    }

    [Fact]
    public async Task A_canceled_connect_fails_the_account_but_neither_the_worker_nor_the_other_accounts()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var bad = await kit.AddAccountAsync(a.Id, "bad@example.com", "Bad");
        boxes.Connect(a.Id, bad.Id);
        var good = await kit.AddAccountAsync(a.Id, "good@example.com", "Good");
        Fill(boxes.Connect(a.Id, good.Id), "INBOX", 2);
        var services = new ServiceCollection().AddSingleton<IMailServerFactory>(new CancelingFactory(bad.Id, boxes)).BuildServiceProvider();
        var worker = new SyncWorker(services, kit.App.Services.GetRequiredService<SyncRound>(), NullLogger<SyncWorker>.Instance);

        Assert.Equal(1, await worker.RunOnceAsync(CancellationToken.None));                       // the good account was synced

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunOnceAsync(stopping.Token));      // a real stop still stops
    }
}
