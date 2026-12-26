using Base.Data;
using Mail.Inbox;
using Mail.Organize;
using Mail.Tests.Fakes;

namespace Mail.Tests.Inbox;

/// <summary>One row per conversation: what is grouped, counted and marked, and which mails a chosen row stands for. Made-up mail only (SEC-06).</summary>
public sealed class ThreadListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static async Task AddAsync(ToolHarness h, Person who, Guid account, string folder, string role, long uid, string thread, int hour,
        string? id = null, bool seen = true, bool starred = false, bool file = false, string from = "Lena Muster <lena@example.com>")
    {
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, complete) values ($1, $2, $3, $3, $4, true) on conflict do nothing", Ct, who.Id, account, folder, role);
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            values ($1, $2, $3, $4, $5, $6, $7, 'Plan', $8, 'x', $9, $10, $11, 10)
            """, Ct, who.Id, account, folder, uid, id ?? folder + "-" + uid, thread, from, Start.AddHours(hour), seen, starred, file);
    }

    private static async Task<MailList> ListAsync(ToolHarness h, Person who, MailQuery query) => (await h.RunAsync(who, h.Svc<ListMail>(), query)).Value;

    private static MailQuery Grouped(string place = "inbox") => new(place, Page: 1, Threads: true);

    [Fact]
    public async Task A_conversation_is_one_row_with_its_newest_mail_its_count_and_the_marks_of_all()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Work");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 1, "t1", 1, id: "a", seen: false, starred: true);
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 2, "t1", 2, id: "b", file: true);
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 3, "t1", 5, id: "c");
        await AddAsync(h, mia, mia.Account, "Sent", "sent", 1, "t1", 3, id: "own");
        await AddAsync(h, mia, mia.Account, "Club", "label", 1, "t1", 2, id: "b");          // the same mail under a label counts once
        await AddAsync(h, mia, mia.Account, "Trash", "trash", 1, "t1", 4, id: "gone");
        await AddAsync(h, mia, work, "INBOX", "inbox", 1, "t1", 4, id: "w");                // the same number in another account is another conversation
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 4, "", 6, id: "lone1");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 5, "", 0, id: "lone2");

        var list = await ListAsync(h, mia, Grouped());

        Assert.Equal(4, list.Total);
        Assert.Equal(["lone1", "c", "w", "lone2"], list.Items.Items.Select(r => r.GmailId));
        var talk = list.Items.Items[1];
        Assert.Equal((4, false, true, true), (talk.Count, talk.Seen, talk.Starred, talk.HasAttachments));
        Assert.Equal((1, true), (list.Items.Items[2].Count, list.Items.Items[2].Seen));
        Assert.Equal(1, (await ListAsync(h, mia, Grouped("trash"))).Items.Items.Single().Count);
        // without the word every mail has its row, as for the tools
        Assert.Equal(6, (await ListAsync(h, mia, new MailQuery("inbox", Page: 1))).Total);
        Assert.All((await ListAsync(h, mia, new MailQuery("inbox", Page: 1))).Items.Items, r => Assert.Equal(0, r.Count));
        // starred and drafts are about single mails
        Assert.Equal(0, (await ListAsync(h, mia, Grouped("starred"))).Items.Items.Single().Count);
        foreach (var sort in new[] { MailSort.From, MailSort.Subject, MailSort.Account })
            Assert.Equal(4, (await ListAsync(h, mia, Grouped() with { Sort = sort })).Items.Items.Count);
    }

    [Fact]
    public async Task A_filter_keeps_the_conversation_and_the_opened_older_mail_marks_and_keeps_its_row()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 1, "t1", 1, id: "a", seen: false, file: true);
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 2, "t1", 9, id: "b");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 3, "t2", 5, id: "c");

        var unread = await ListAsync(h, mia, Grouped() with { States = ["unread", "attachments"] });
        Assert.Equal((1, "b"), (unread.Total, unread.Items.Items.Single().GmailId));
        // no one mail meets both
        Assert.Equal(0, (await ListAsync(h, mia, Grouped() with { States = ["unread", "starred"] })).Total);

        await h.Data.Write.ExecAsync("update mail_header set seen = true where owner_id = $1", Ct, mia.Id);
        var kept = await ListAsync(h, mia, Grouped() with { States = ["unread"], Open = new OpenMail(mia.Account, "a", Locate: true) });
        Assert.True(kept.Items.Items.Single().HoldsOpen);
        Assert.Equal(1, kept.Total);
    }

    [Fact]
    public async Task Pages_and_the_place_of_the_opened_mail_count_conversations()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        for (var i = 0; i < 30; i++)
        {
            await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 2 * i + 1, "t" + i, i, id: "old" + i);
            await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 2 * i + 2, "t" + i, 100 + i, id: "new" + i);
        }

        var first = await ListAsync(h, mia, Grouped() with { Limit = 25 });
        var second = await ListAsync(h, mia, Grouped() with { Limit = 25, Page = 9 });
        var found = await ListAsync(h, mia, Grouped() with { Limit = 25, Open = new OpenMail(mia.Account, "old0", Locate: true) });

        Assert.Equal((30, 25), (first.Total, first.Items.Items.Count));
        Assert.Equal((2, 5), (second.Number, second.Items.Items.Count));
        Assert.Equal(2, found.Number);
        Assert.Equal("new0", found.Items.Items.Single(r => r.HoldsOpen).GmailId);
    }

    [Fact]
    public async Task The_unread_numbers_count_conversations_and_a_strangers_rows_are_neither_counted_nor_taken()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var olga = await h.AddAsync("Olga");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 1, "t1", 1, seen: false);
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 2, "t1", 2, seen: false);
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 3, "", 3, seen: false);
        await AddAsync(h, olga, olga.Account, "INBOX", "inbox", 1, "t1", 1, seen: false);

        var list = await ListAsync(h, mia, Grouped());
        Assert.Equal(2, list.Unread);
        await BoxMenu.RefreshAsync(h.Data.Write, mia.Id, Ct);
        Assert.Equal(2, BoxMenu.Unread(mia.Id));

        var row = list.Items.Items.Single(r => r.Count == 2).RowId;
        var mine = (await h.RunAsync(mia, h.Svc<ResolveRows>(), new RowChoice([row], Threads: true))).Value;
        Assert.Equal(["INBOX-1", "INBOX-2"], mine.Mails.Select(m => m.Id));
        var stranger = (await h.RunAsync(olga, h.Svc<ResolveRows>(), new RowChoice([row], Threads: true))).Value;
        Assert.Empty(stranger.Mails);
        Assert.Equal(1, stranger.Gone);
        Assert.Equal(1, (await ListAsync(h, olga, Grouped())).Items.Items.Single().Count);
    }

    [Fact]
    public async Task More_than_two_thousand_mails_are_refused_in_words()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await AddAsync(h, mia, mia.Account, "INBOX", "inbox", 1, "t1", 1);
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            select $1, $2, 'INBOX', n, 'm' || n, 't1', 'a@example.com', 'x', now(), 'x', true, false, false, 1 from generate_series(2, 2001) n
            """, Ct, mia.Id, mia.Account);
        var newest = (await ListAsync(h, mia, Grouped())).Items.Items.Single();

        var many = await h.RunAsync(mia, h.Svc<ResolveRows>(), new RowChoice([newest.RowId], Threads: true));

        Assert.Equal("organize.too_many", many.Error!.Code);
    }
}
