using Base.Data;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Sync;

namespace Mail.Tests.Inbox;

/// <summary>
/// The lists and conversations sort by the time the server took a mail in, not by the Date line a sender writes as they like: a mail dated 2030 does not stay on top. A row cached before Mail kept that time sorts by its
/// Date header until the sync has asked for the time, and for that asks for nothing else of the mail.
/// </summary>
public class ArrivalTests
{
    private const string Inbox = "INBOX", Trash = "[Gmail]/Trash";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(ToolHarness H, Person Mia)> StartAsync()
    {
        var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        return (h, mia);
    }

    private static MailHeader Add(ToolHarness h, string folder, string subject, DateTimeOffset dated, DateTimeOffset arrived)
    {
        var mail = h.Server.Add(folder, "anna@example.com", subject, "text", date: dated);
        h.Server.Arrived[mail.GmailId] = arrived;
        return mail;
    }

    private static async Task RoundAsync(ToolHarness h, Person who)
    {
        await using var server = (await h.Fake.OpenAsync(who.Id, who.Account, Ct))!;
        await h.Svc<SyncRound>().RunAsync(who.Id, who.Account, server, Ct);
    }

    private static async Task<List<string>> ListAsync(ToolHarness h, Person who, string? after = null, int limit = 50) =>
        [.. (await h.RunAsync(who, h.Svc<ListMail>(), new MailQuery("inbox", after, limit))).Value.Items.Items.Select(r => r.Subject)];

    [Fact]
    public async Task A_mail_dated_2030_stands_where_it_arrived_in_the_list_the_tool_and_the_pages()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        Add(h, Inbox, "From the future", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), Day);
        Add(h, Inbox, "Yesterday", Day.AddDays(1), Day.AddDays(1));
        Add(h, Inbox, "Today", Day.AddDays(2), Day.AddDays(2));
        await RoundAsync(h, mia);

        Assert.Equal(["Today", "Yesterday", "From the future"], await ListAsync(h, mia));
        // the next page goes on by the same order
        var first = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", null, 2))).Value.Items;
        Assert.Equal(["From the future"], await ListAsync(h, mia, first.Next, 2));

        var (error, listed) = await h.CallAsync(mia, "list_mail", new { folder = Inbox });
        Assert.False(error);
        var mails = ToolHarness.P(listed, "mails")!.AsArray();
        Assert.Equal(["Today", "Yesterday", "From the future"], mails.Select(m => ToolHarness.P(m, "subject")!.GetValue<string>()));
    }

    [Fact]
    public async Task A_conversation_in_the_trash_goes_by_the_arrival_too()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var early = Add(h, Trash, "early", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), Day);
        var late = Add(h, Trash, "late", Day.AddDays(1), Day.AddDays(1));
        foreach (var mail in new[] { early, late })
        {
            var at = h.Server.Mails.FindIndex(m => m.GmailId == mail.GmailId);
            h.Server.Mails[at] = h.Server.Mails[at] with { ThreadId = "th" };
            h.Server.Bodies[(Trash, mail.Uid)] = h.Server.Bodies[(Trash, mail.Uid)] with { Header = h.Server.Mails[at], Text = "text of " + mail.Subject };
        }
        await RoundAsync(h, mia);

        var page = await (await h.Kit.Client.SendAsync(h.Kit.Get($"/mail/{mia.Account:D}/{late.GmailId}", mia.Session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.True(page.IndexOf("text of late", StringComparison.Ordinal) < page.IndexOf("text of early", StringComparison.Ordinal), "the newest by arrival is on top");
    }

    [Fact]
    public async Task An_old_row_keeps_its_place_until_the_time_is_known_and_is_filled_without_reading_any_mail_again()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        await RoundAsync(h, mia);          // the folders are known
        // three mails cached before Mail kept the arrival; the middle one arrived long after it says it was written
        var oldest = Add(h, Inbox, "Oldest", Day, Day);
        var middle = Add(h, Inbox, "Middle", Day.AddDays(1), Day.AddDays(4));
        var newest = Add(h, Inbox, "Newest", Day.AddDays(2), Day.AddDays(2));
        foreach (var m in new[] { oldest, middle, newest })
            await h.Data.Write.ExecAsync("""
                insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
                values ($1, $2, 'INBOX', $3, $4, $5, 'anna@example.com', $6, $7, 'text', false, false, false, 4)
                """, Ct, mia.Id, mia.Account, (long)m.Uid, m.GmailId, m.ThreadId, m.Subject, m.Date);
        await h.Data.Write.ExecAsync("update mail_sync set last_uid = $2, low_uid = 1, complete = true where account_id = $1 and folder_id = 'INBOX'", Ct, mia.Account, (long)newest.Uid);
        Assert.Equal(["Newest", "Middle", "Oldest"], await ListAsync(h, mia));          // by the Date header

        h.Factory.Calls.Clear();
        h.Server.ArrivalsAsked.Clear();
        await using (var server = (await h.Factory.OpenAsync(mia.Id, mia.Account, Ct))!)
            await h.Svc<SyncRound>().RunAsync(mia.Id, mia.Account, server, Ct);
        Assert.Equal(["Middle", "Newest", "Oldest"], await ListAsync(h, mia));          // by the arrival
        Assert.Equal([(Inbox, 3)], h.Server.ArrivalsAsked);
        Assert.DoesNotContain(h.Factory.Calls, c => c.StartsWith("Body:", StringComparison.Ordinal) || c.StartsWith("Attachment:", StringComparison.Ordinal) || c.StartsWith("ReadThread", StringComparison.Ordinal));

        // and it is asked once: the next round has nothing left to fill
        await RoundAsync(h, mia);
        Assert.Single(h.Server.ArrivalsAsked);
    }
}
