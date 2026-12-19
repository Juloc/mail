using Base.Data;
using Mail.Tools;
using static Mail.Tests.ToolHarness;

namespace Mail.Tests;

/// <summary>The read tools answer from Mail's own header cache (mail_sync, mail_header) without opening Gmail; what must ask Gmail live gives up with mail.slow. Made-up mail only (SEC-06).</summary>
public class ToolCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task FolderAsync(ToolHarness h, Person p, string id, string name, string role, int unread) =>
        h.Data.Write.ExecAsync("insert into mail_sync (account_id, owner_id, folder_id, name, role, unread) values ($1, $2, $3, $4, $5, $6)", Ct, p.Account, p.Id, id, name, role, unread);

    private static Task HeaderAsync(ToolHarness h, Person p, string folder, int uid, string subject, int minutesAgo) =>
        h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, thread_id, from_text, subject, date, snippet) values ($1, $2, $3, $4, 't', 'anna@example.com', $5, now() - make_interval(mins => $6), 'A short snippet.')",
            Ct, p.Id, p.Account, folder, (long)uid, subject, minutesAgo);

    [Fact]
    public async Task List_folders_answers_from_the_cache_without_opening_the_mailbox()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await FolderAsync(h, mia, "INBOX", "Inbox", "inbox", 3);
        await FolderAsync(h, mia, "Sent", "Sent", "sent", 0);

        var (isError, body) = await h.CallAsync(mia, "list_folders");

        Assert.False(isError);
        var folders = P(body, "folders")!.AsArray();
        Assert.Equal(2, folders.Count);
        Assert.Equal(3, P(folders.Single(f => P(f, "id")!.GetValue<string>() == "INBOX"), "unread")!.GetValue<int>());
        Assert.Equal(0, h.Factory.Opens);
    }

    [Fact]
    public async Task List_folders_without_a_first_sync_asks_the_mailbox_live()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");

        var (isError, body) = await h.CallAsync(mia, "list_folders");

        Assert.False(isError);
        Assert.NotEmpty(P(body, "folders")!.AsArray());
        Assert.Equal(1, h.Factory.Opens);
    }

    [Fact]
    public async Task List_mail_answers_from_the_cache_newest_first_and_by_since_oldest_first()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await FolderAsync(h, mia, "INBOX", "Inbox", "inbox", 0);
        for (var uid = 1; uid <= 5; uid++) await HeaderAsync(h, mia, "INBOX", uid, "Mail " + uid, 100 - uid);

        var (_, newest) = await h.CallAsync(mia, "list_mail", new { max = 2 });
        Assert.Equal(["Mail 5", "Mail 4"], P(newest, "mails")!.AsArray().Select(m => P(m, "subject")!.GetValue<string>()));
        Assert.Equal(5, P(newest, "next")!.GetValue<int>());

        var (_, after) = await h.CallAsync(mia, "list_mail", new { since = 2, max = 2 });
        Assert.Equal(["Mail 3", "Mail 4"], P(after, "mails")!.AsArray().Select(m => P(m, "subject")!.GetValue<string>()));
        Assert.Equal(4, P(after, "next")!.GetValue<int>());

        var (_, none) = await h.CallAsync(mia, "list_mail", new { since = 5 });
        Assert.Empty(P(none, "mails")!.AsArray());
        Assert.Equal(5, P(none, "next")!.GetValue<int>());
        Assert.Equal(0, h.Factory.Opens);
    }

    [Fact]
    public async Task A_folder_the_cache_does_not_keep_is_asked_live()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await FolderAsync(h, mia, "INBOX", "Inbox", "inbox", 0);
        h.Server.Add("[Gmail]/All Mail", "anna@example.com", "Old news", "Text.");

        var (isError, body) = await h.CallAsync(mia, "list_mail", new { folder = "[Gmail]/All Mail" });

        Assert.False(isError);
        Assert.Equal("Old news", P(P(body, "mails")![0], "subject")!.GetValue<string>());
        Assert.Equal(1, h.Factory.Opens);
    }

    [Fact]
    public async Task Another_persons_cache_is_never_listed()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var leo = await h.AddAsync("Leo");
        await FolderAsync(h, mia, "INBOX", "Inbox", "inbox", 1);
        await FolderAsync(h, leo, "INBOX", "Inbox", "inbox", 1);
        await FolderAsync(h, leo, "Secret", "Secret", "label", 9);
        await HeaderAsync(h, mia, "INBOX", 1, "Mias mail", 5);
        await HeaderAsync(h, leo, "INBOX", 1, "Leos mail", 5);

        var (_, folders) = await h.CallAsync(mia, "list_folders");
        var (_, mails) = await h.CallAsync(mia, "list_mail");

        Assert.Equal(["INBOX"], P(folders, "folders")!.AsArray().Select(f => P(f, "id")!.GetValue<string>()));
        Assert.Equal(["Mias mail"], P(mails, "mails")!.AsArray().Select(m => P(m, "subject")!.GetValue<string>()));
        Assert.Equal(0, h.Factory.Opens);
    }

    [Fact]
    public async Task A_live_call_that_hangs_answers_mail_slow()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        h.Factory.Hang = true;

        var (isError, body) = await h.CallAsync(mia, "search_mail", new { query = "plan" });

        Assert.True(isError);
        Assert.Equal("mail.slow", P(body, "error")!.GetValue<string>());
    }
}
