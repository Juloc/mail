using Base.Data;
using Mail.Inbox;
using Mail.Sync;

namespace Mail.Tests.Inbox;

/// <summary>The unread number follows the server also for old mail, and a folder not copied to its end says the server's number. Made-up mail only (SEC-06).</summary>
public sealed class UnreadCountTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_mail_far_down_that_is_read_elsewhere_is_read_in_the_copy_after_a_round()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        for (var i = 0; i < SyncRound.Window + 20; i++) h.Server.Add("INBOX", "Ben <ben@example.com>", "Nr " + i, "x", seen: i > 0);          // only the oldest is unread

        async Task RoundAsync()
        {
            await using var server = (await h.Factory.OpenAsync(mia.Id, mia.Account, Ct))!;
            await h.Svc<SyncRound>().RunAsync(mia.Id, mia.Account, server, Ct);
        }

        Task<long> UnreadRowsAsync() => h.Data.Write.ScalarAsync<long>("select count(*) from mail_header where owner_id = $1 and not seen", Ct, mia.Id);

        await RoundAsync();
        Assert.Equal(1, await UnreadRowsAsync());
        var oldest = h.Server.Mails[0];
        await using (var server = (await h.Factory.OpenAsync(mia.Id, mia.Account, Ct))!) await server.SetFlagsAsync("INBOX", [oldest.Uid], true, true, Ct);
        await RoundAsync();
        Assert.Equal(0, await UnreadRowsAsync());
        Assert.Equal(1, await h.Data.Write.ScalarAsync<long>("select count(*) from mail_header where owner_id = $1 and starred", Ct, mia.Id));

        // not copied to its end: the server's number, whatever the copy holds
        await h.Data.Write.ExecAsync("update mail_sync set complete = false, unread = 7 where owner_id = $1 and folder_id = 'INBOX'", Ct, mia.Id);
        var list = await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox"));
        Assert.Equal(7, list.Value.Unread);
    }
}
