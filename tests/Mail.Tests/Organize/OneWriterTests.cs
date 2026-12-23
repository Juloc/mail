using Microsoft.Extensions.DependencyInjection;
using Base.Data;
using Mail.Organize;
using Mail.Sync;

namespace Mail.Tests;

/// <summary>
/// One writer per folder: the sync round (the watcher's and the slow one) and what a person does to mails take the same lock, so a round that has already read the old state of a mail cannot write it back over the step.
/// The round is held right after the server told it the flags; the step must wait, and afterwards the server and Mail's copy both say what the person did.
/// </summary>
public class OneWriterTests
{
    private const string Inbox = "INBOX";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A round of the account that has read the flags of the inbox and waits to write them.</summary>
    private static async Task<(Task Round, TaskCompletionSource Go)> HeldRoundAsync(ToolHarness h, Person who)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Server.AfterHeads = async (folder, max) =>
        {
            if (folder != Inbox || max != SyncRound.Window) return;          // the flags of the newest mails
            h.Server.AfterHeads = null;
            read.TrySetResult();
            await go.Task;
        };
        var server = (await h.Fake.OpenAsync(who.Id, who.Account, Ct))!;
        var round = h.Svc<SyncRound>().RunAsync(who.Id, who.Account, server, Ct);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return (round, go);
    }

    private static async Task<(ToolHarness H, Person Mia)> StartAsync()
    {
        var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await OrganizeTests.SeedRolesAsync(h, mia.Id, mia.Account);
        return (h, mia);
    }

    private static async Task<bool> CachedSeenAsync(ToolHarness h, Guid account) =>
        (await h.Data.Write.QueryAsync("select seen from mail_header where account_id = $1 and folder_id = 'INBOX'", r => r.GetBoolean(0), Ct, account)).Single();

    [Fact]
    public async Task A_round_that_has_read_the_old_flags_cannot_write_them_over_a_persons_step()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var (round, go) = await HeldRoundAsync(h, mia);

        var mark = h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.GmailId], true));
        Assert.NotSame(mark, await Task.WhenAny(mark, Task.Delay(500, Ct)));
        Assert.False(h.Server.Mails.Single().Seen);          // the step has not touched the mailbox while the round holds the folder

        go.SetResult();
        await round;
        Assert.True((await mark).Ok);
        Assert.True(h.Server.Mails.Single().Seen);
        Assert.True(await CachedSeenAsync(h, mia.Account));
    }

    [Fact]
    public async Task Opening_a_mail_marks_it_read_through_the_same_lock()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var (round, go) = await HeldRoundAsync(h, mia);

        // the page is answered while the round holds the folder; the mailbox is only told after the round
        var open = await h.Kit.Client.SendAsync(h.Kit.Get($"/mail/{mia.Account:D}/{m.GmailId}", mia.Session), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, open.StatusCode);
        var marks = h.Kit.App.Services.GetRequiredService<Mail.Reading.ReadMarks>();
        Assert.NotSame(marks.DrainedAsync(), await Task.WhenAny(marks.DrainedAsync(), Task.Delay(500, Ct)));
        Assert.False(h.Server.Mails.Single().Seen);

        go.SetResult();
        await round;
        await marks.DrainedAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(h.Server.Mails.Single().Seen);
        Assert.True(await CachedSeenAsync(h, mia.Account));
    }
}
