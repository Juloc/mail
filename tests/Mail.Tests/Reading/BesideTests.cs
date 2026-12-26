using System.Net;
using System.Text.RegularExpressions;
using Mail.Data.Mailbox;

namespace Mail.Tests.Reading;

/// <summary>The list beside an opened mail: the same rows as the list page for the same <c>from</c>, only the caller's mail, a search asked once, a failing search, the open mail's row and the live part.</summary>
public sealed partial class BesideTests
{
    private const string Ben = "Ben Muster <ben@example.com>";
    private static readonly DateTimeOffset Day = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), statements=(\d+), bytes=(\d+)")]
    private static partial Regex Counts();

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), kb=(\d+)")]
    private static partial Regex Budget();

    private static async Task<List<MailHeader>> MailsAsync(ReadingKit kit, Reader who, int count, string folder = "INBOX", string subject = "Plan")
    {
        var added = Enumerable.Range(0, count).Select(i => who.Server.InThread($"th-{folder}-{subject}-{i}", folder, Ben, $"{subject} {i:00}", "the words", seen: i % 3 != 0, date: Day.AddMinutes(i))).ToList();
        await kit.SyncAsync(who);
        return added;
    }

    /// <summary>The part of the page that is the list beside the mail; empty when there is none.</summary>
    private static string Side(string page)
    {
        var from = page.IndexOf("split-side", StringComparison.Ordinal);
        return from < 0 ? "" : page[from..page.IndexOf("split-entry", from, StringComparison.Ordinal)];
    }

    private static List<string> Ids(string html, Reader who) =>
        [.. Regex.Matches(html, $"href=\"/mail/{who.Account:D}/([^\"?#]+)(?=[\"#]|\\?from=)[^\"]*\"").Select(m => m.Groups[1].Value).Distinct()];

    private static string Open(Reader who, string id, string from) => ReadingKit.Address(who, id) + "?from=" + Uri.EscapeDataString(from);

    [Fact]
    public async Task The_list_beside_a_mail_is_the_list_it_was_opened_from()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Side");
        var inbox = await MailsAsync(kit, a, 55);
        var sent = await MailsAsync(kit, a, 3, "[Gmail]/Sent Mail", "Answer");

        var next = "/?page=2";
        foreach (var from in new[] { "/", "/?state=unread", "/sent", next })
        {
            var list = Ids(await kit.PageAsync(a, from), a);
            Assert.NotEmpty(list);
            var open = from == "/sent" ? sent[0] : from == next ? inbox[0] : inbox[^1];
            var side = Side(await kit.PageAsync(a, Open(a, open.GmailId, from)));
            Assert.Equal(list, Ids(side, a).Where(list.Contains).ToList());
            if (from != "/?state=unread") Assert.Equal(list, Ids(side, a).Take(list.Count).ToList());         // the open mail is read by now, so the unread list has lost it
            Assert.Contains($"name=\"list\" value=\"{from}\"", side);          // the bar asks the mail's own address and carries the list
            if (from != "/") Assert.Contains("?from=" + Uri.EscapeDataString(from) + "#row-", side);       // every row keeps the list and its page
        }
    }

    [Fact]
    public async Task The_list_beside_a_mail_has_pages_both_ways_and_starts_where_the_mail_is()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pages");
        var mails = await MailsAsync(kit, a, 55);          // the oldest five are on the second page

        // no page in "from", or a page the mail has left: the list starts on the page that holds it
        foreach (var from in new[] { "/", "/?page=1" })
        {
            var side = Side(await kit.PageAsync(a, Open(a, mails[1].GmailId, from)));
            Assert.Contains("data-page=\"2\" data-size=\"50\" data-total=\"55\"", side);
            var row = Regex.Match(side, "<a [^>]*class=\"row wrap\"[^>]*aria-current[^>]*>", RegexOptions.Singleline).Value;
            Assert.Contains("from=" + Uri.EscapeDataString("/?page=2"), row);
            // the pager adds its rows to the list above it, asked of the live part
            var id = Regex.Match(side, "<ul [^>]*id=\"(rows-[0-9a-f]{12})\"").Groups[1].Value;
            Assert.NotEmpty(id);
            Assert.Contains($"data-into=\"{id}\"", side);
            Assert.Contains("data-part=\"/mail/beside?", side);
        }
        var first = await kit.PageAsync(a, $"/mail/beside?account={a.Account:D}&id={mails[1].GmailId}&from=%2F&size=50&page=1");
        Assert.Equal(50, Ids(first, a).Count);
        Assert.DoesNotContain("b-pager", first);

        // "page" of the mail's address is the list's page without script
        var asked = Side(await kit.PageAsync(a, ReadingKit.Address(a, mails[1].GmailId) + "?page=1"));
        Assert.Contains("data-page=\"1\"", asked);
    }

    [Fact]
    public async Task Putting_the_opened_mail_away_opens_the_next_of_its_list_at_the_end_the_one_above_and_the_last_one_leads_to_the_list()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Next");
        var mails = await MailsAsync(kit, a, 4);          // newest first: 3, 2, 1, 0

        async Task<string> Put(int mail, string step, string from = "/")
        {
            var answer = await kit.PostAsync(a, "/mail/act", [new("account", a.Account.ToString("D")), new("id", mails[mail].GmailId), new("next", from), new("page", Open(a, mails[mail].GmailId, from)), new("do", step),
                new("_back", Open(a, mails[mail].GmailId, from) + "\n/")]);          // what a browser sends along (base decision 1061): the page of the mail that just left is not where to go
            Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
            return answer.Headers.Location!.OriginalString;
        }

        Assert.StartsWith(ReadingKit.Address(a, mails[1].GmailId), await Put(2, "archive"));          // the one below
        Assert.StartsWith(ReadingKit.Address(a, mails[1].GmailId), await Put(0, "trash"));            // nothing below the oldest: the one above
        Assert.StartsWith(ReadingKit.Address(a, mails[3].GmailId), await Put(1, "archive"));
        Assert.Equal("/", await Put(3, "trash"));                                                     // none is left: the list
    }

    [Fact]
    public async Task A_mail_opened_outside_a_list_leads_back_to_where_it_came_from()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Coupon");
        var mails = await MailsAsync(kit, a, 2);

        var answer = await kit.PostAsync(a, "/mail/act", [new("account", a.Account.ToString("D")), new("id", mails[1].GmailId), new("next", "/coupons"), new("page", Open(a, mails[1].GmailId, "/coupons")), new("do", "archive")]);

        Assert.Equal("/coupons", answer.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_subject_stands_once_on_a_phone_in_the_page_and_not_cut_in_the_bar()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Once");
        var mails = await MailsAsync(kit, a, 1);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mails[0].GmailId));

        Assert.Contains("class=\"page-head keep-title\"", page);
        Assert.DoesNotContain("<h2>Plan", page);
    }

    [Fact]
    public async Task The_open_mail_stays_in_a_list_of_unread_mails()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Unread");
        var mails = await MailsAsync(kit, a, 4);          // 0 and 3 are unread

        var side = Side(await kit.PageAsync(a, Open(a, mails[3].GmailId, "/?state=unread")));

        Assert.Equal([mails[3].GmailId, mails[0].GmailId], Ids(side, a));
        Assert.Contains("aria-current", side);
    }

    [Fact]
    public async Task The_open_mail_is_marked_in_the_list_and_shown_as_read()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Mark");
        var mails = await MailsAsync(kit, a, 4);          // 0 and 3 are unread

        var side = Side(await kit.PageAsync(a, ReadingKit.Address(a, mails[3].GmailId)));

        var row = Regex.Match(side, "<a [^>]*class=\"row wrap\"[^>]*aria-current[^>]*>.*?</a>", RegexOptions.Singleline).Value;
        Assert.Contains($"/{mails[3].GmailId}#row-", row);
        Assert.DoesNotContain("unread", row);
        Assert.Contains("split-who unread", side);                     // mail 0 still is
        Assert.Single(Regex.Matches(side, "class=\"row wrap\"[^>]*aria-current"));
    }

    [Fact]
    public async Task A_foreign_account_shows_nothing_and_an_address_that_is_no_list_is_the_inbox()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Own");
        var b = await kit.PersonAsync("Ben Own", address: "ben@example.com");
        var own = await MailsAsync(kit, a, 3);
        await MailsAsync(kit, b, 3, subject: "Secret");

        var foreign = await kit.PageAsync(a, Open(a, own[0].GmailId, "/?account=" + b.Account.ToString("D")));
        Assert.DoesNotContain("Secret", foreign);
        Assert.Empty(Ids(Side(foreign), a));
        Assert.Empty(Ids(Side(foreign), b));

        var inbox = Ids(await kit.PageAsync(a, "/"), a);
        foreach (var from in new[] { "//evil.example.com/", "https://evil.example.com/?q=x", "/settings", "/nothing" })
        {
            var side = Side(await kit.PageAsync(a, Open(a, own[0].GmailId, from)));
            Assert.Equal(inbox, Ids(side, a));
            Assert.DoesNotContain("evil.example.com", side);
        }

        // the live part with another person's account and mail in it: the caller's own mail only
        var part = await kit.PageAsync(b, $"/mail/beside?account={a.Account:D}&id={own[0].GmailId}&from={Uri.EscapeDataString("/?account=" + a.Account.ToString("D"))}");
        Assert.DoesNotContain("Plan", part);
    }

    [Fact]
    public async Task Mails_opened_from_a_search_ask_the_servers_search_once()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Find");
        var mails = await MailsAsync(kit, a, 4);          // 0 and 3 are unread

        foreach (var m in new[] { mails[1], mails[0], mails[2], mails[3] })
        {
            var side = Side(await kit.PageAsync(a, Open(a, m.GmailId, "/?q=Plan")));
            Assert.Equal(4, Ids(side, a).Count);
        }
        await kit.PageAsync(a, $"/mail/beside?account={a.Account:D}&id={mails[0].GmailId}&from={Uri.EscapeDataString("/?q=Plan")}");
        Assert.Single(a.Server.Searches);

        // the mails opened before are read in the kept answer
        var last = Side(await kit.PageAsync(a, Open(a, mails[1].GmailId, "/?q=Plan")));
        Assert.DoesNotContain("split-who unread", last);
    }

    [Fact]
    public async Task A_search_that_fails_leaves_the_mail()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Fail");
        var mails = await MailsAsync(kit, a, 2);
        a.Server.FailSearches = true;

        var page = await kit.PageAsync(a, Open(a, mails[0].GmailId, "/?q=Plan"));

        Assert.Contains("the words", page);
        Assert.Contains("split-entry", page);
        Assert.DoesNotContain("split-side", page);
    }

    [Fact]
    public async Task The_pill_shows_archive_as_a_key_and_keeps_the_rest_behind_the_dots_the_trash_last()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pill");
        var mails = await MailsAsync(kit, a, 1);
        var page = await kit.PageAsync(a, ReadingKit.Address(a, mails[0].GmailId));

        var dock = page[page.IndexOf("actions-dock", StringComparison.Ordinal)..];
        var menu = dock.IndexOf("act-menu", StringComparison.Ordinal);
        int At(string value) => dock.IndexOf($"value=\"{value}\"", StringComparison.Ordinal);
        Assert.InRange(At("archive"), 1, menu);
        Assert.True(menu < At("move") && At("move") < At("unread") && At("unread") < At("star") && At("star") < At("trash"), "move, unread, star, then the trash");
    }

    [Fact]
    public async Task The_live_part_needs_mail_read_and_the_page_keeps_its_budget()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Budget");
        var mails = await MailsAsync(kit, a, 55);
        var part = $"/mail/beside?account={a.Account:D}&id={mails[0].GmailId}&from=%2F";

        var (_, stranger) = await kit.Kit.AddPersonAsync("Nora None", "none");
        Assert.NotEqual(HttpStatusCode.OK, (await kit.Kit.Client.SendAsync(kit.Kit.Get(part, stranger))).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await kit.Kit.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, part))).StatusCode);
        Assert.Contains("split-list", await kit.PageAsync(a, part));

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mails[0].GmailId));
        Assert.Contains("data-region=\"mail\"", page);
        var response = await kit.GetAsync(a, ReadingKit.Address(a, mails[1].GmailId));
        var counts = Counts().Match(response.Headers.GetValues("X-Base-Counts").Single());
        var budget = Budget().Match(response.Headers.GetValues("X-Base-Budget").Single());
        Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value));
        Assert.True(int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), $"{counts.Groups[2]} trips");
        Assert.True(int.Parse(counts.Groups[4].Value) <= int.Parse(budget.Groups[3].Value) * 1000, $"{counts.Groups[4]} bytes");
    }
}
