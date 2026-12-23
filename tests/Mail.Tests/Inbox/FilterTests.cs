using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Places;
using Mail.Sync;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Inbox;

/// <summary>The filters of the lists: states, accounts and days, alone and together, from the address of the page, of its live part and of the service. Made-up mail only (SEC-06).</summary>
public sealed partial class FilterTests
{
    private const string In = "INBOX";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Day = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex("Mail [A-Z][a-z]+")]
    private static partial Regex Subjects();

    private sealed record World(ToolHarness H, Person Mia, Guid Work, Tests.Fakes.FakeMailServer WorkServer) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private static void Add(Tests.Fakes.FakeMailServer server, string subject, int daysAfter, bool seen = true, bool starred = false, bool file = false)
    {
        var mail = server.Add(In, "Ben <ben@example.com>", subject, "text", seen, starred, Day.AddDays(daysAfter));
        if (file) server.Mails[server.Mails.IndexOf(mail)] = mail with { HasAttachments = true };
    }

    private static async Task RoundAsync(ToolHarness h, Person who, Guid account)
    {
        await using var server = (await h.Fake.OpenAsync(who.Id, account, Ct))!;
        await h.Svc<SyncRound>().RunAsync(who.Id, account, server, Ct);
    }

    // two accounts with mail of every kind, one mail a day
    private static async Task<World> StartAsync()
    {
        var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, workServer) = await h.AddAccountAsync(mia, "mia.work@example.com");
        Add(h.Server, "Mail Plain", 0);
        Add(h.Server, "Mail Unread", 1, seen: false);
        Add(h.Server, "Mail Star", 2, starred: true);
        Add(h.Server, "Mail File", 3, file: true);
        Add(h.Server, "Mail All", 4, seen: false, starred: true, file: true);
        Add(workServer, "Mail Work", 5, seen: false);
        Add(workServer, "Mail Office", 6, file: true);
        await RoundAsync(h, mia, mia.Account);
        await RoundAsync(h, mia, work);
        return new World(h, mia, work, workServer);
    }

    private static async Task<string> PageAsync(ToolHarness h, Person who, string url)
    {
        var response = await h.Kit.Client.SendAsync(h.Kit.Get(url, who.Session), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    // the subjects of the rows, in the order of the list
    private static string[] Listed(string html)
    {
        var from = html.IndexOf("<tbody", StringComparison.Ordinal);
        return from < 0 ? [] : [.. Subjects().Matches(html[from..html.IndexOf("</tbody>", from, StringComparison.Ordinal)]).Select(m => m.Value).Distinct()];
    }

    [Fact]
    public async Task Every_filter_and_their_combinations_narrow_the_list()
    {
        await using var w = await StartAsync();
        async Task Expect(string url, params string[] subjects) => Assert.Equal(subjects, Listed(await PageAsync(w.H, w.Mia, url)));

        await Expect("/", "Mail Office", "Mail Work", "Mail All", "Mail File", "Mail Star", "Mail Unread", "Mail Plain");
        await Expect("/?state=unread", "Mail Work", "Mail All", "Mail Unread");
        await Expect("/?state=starred", "Mail All", "Mail Star");
        await Expect("/?state=attachments", "Mail Office", "Mail All", "Mail File");
        // several states: every one narrows
        await Expect("/?state=unread&state=starred", "Mail All");
        await Expect("/?state=unread&state=starred&state=attachments", "Mail All");
        await Expect($"/?account={w.Work:D}", "Mail Office", "Mail Work");
        // several accounts widen
        await Expect($"/?account={w.Work:D}&account={w.Mia.Account:D}&state=unread", "Mail Work", "Mail All", "Mail Unread");
        await Expect($"/?account={w.Work:D}&state=unread", "Mail Work");
        // both days count
        await Expect("/?from=2026-12-12&to=2026-12-13", "Mail File", "Mail Star");
        await Expect("/?from=2026-12-15", "Mail Office", "Mail Work");
        await Expect("/?to=2026-12-10", "Mail Plain");
        await Expect("/?from=2026-12-12&to=2026-12-15&state=attachments&account=" + w.Mia.Account.ToString("D"), "Mail All", "Mail File");
        await Expect("/?from=2026-12-15&to=2026-12-10");

        // the old addresses of the chips
        await Expect("/?filter=unread", "Mail Work", "Mail All", "Mail Unread");
        await Expect("/?filter=attachments", "Mail Office", "Mail All", "Mail File");
        await Expect("/?filter=all&account=" + w.Work.ToString("D"), "Mail Office", "Mail Work");

        // what is no value filters nothing
        await Expect("/?state=nonsense&account=abc&from=yesterday&to=99999-01-01&filter=drop", "Mail Office", "Mail Work", "Mail All", "Mail File", "Mail Star", "Mail Unread", "Mail Plain");
        // the other places take them too
        await Expect("/starred?state=unread", "Mail All");
    }

    [Fact]
    public async Task The_account_of_another_person_finds_nothing_and_opens_nothing()
    {
        await using var w = await StartAsync();
        var bo = await w.H.AddAsync("Bo");
        var page = await PageAsync(w.H, bo, $"/?account={w.Work:D}");
        Assert.Empty(Listed(page));
        Assert.DoesNotContain("Mail Office", page);
        Assert.DoesNotContain("mia.work@example.com", page);
        Assert.Empty(Listed(await PageAsync(w.H, bo, $"/mail/list?place=inbox&account={w.Work:D}&account={w.Mia.Account:D}")));
        var searched = await PageAsync(w.H, bo, $"/?q=Mail&account={w.Work:D}");
        Assert.DoesNotContain("Mail Office", searched);
        Assert.Empty(w.WorkServer.Searches);
        var found = await w.H.RunAsync(bo, w.H.Svc<ListMail>(), new MailQuery("inbox", Accounts: [w.Work]));
        Assert.Empty(found.Value.Items.Items);
        Assert.Equal(0, found.Value.Unread);
    }

    [Fact]
    public async Task A_search_takes_the_days_to_the_server_and_applies_the_states_to_what_it_finds()
    {
        await using var w = await StartAsync();
        var page = await PageAsync(w.H, w.Mia, $"/?q=Mail&state=unread&from=2026-12-11&to=2026-12-14");
        Assert.Equal(["Mail All", "Mail Unread"], Listed(page));
        var days = new SearchDays(new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 14));
        Assert.Equal(days, w.H.Server.SearchedDays[^1]);
        Assert.Equal(days, w.WorkServer.SearchedDays[^1]);

        w.H.Server.SearchedDays.Clear();
        Assert.Equal(["Mail Work"], Listed(await PageAsync(w.H, w.Mia, $"/?q=Mail&state=unread&account={w.Work:D}")));
        Assert.Empty(w.H.Server.SearchedDays);                                   // the account not chosen is not asked
        Assert.Null(w.WorkServer.SearchedDays[^1]);
    }

    [Fact]
    public async Task The_bar_shows_what_the_address_says_and_the_account_filter_only_with_several()
    {
        await using var w = await StartAsync();
        var page = await PageAsync(w.H, w.Mia, $"/?q=Mail&state=unread&account={w.Work:D}&from=2026-12-11");
        Assert.Contains("class=\"fbar\"", page);
        Assert.DoesNotContain("class=\"chips", page);
        Assert.Contains("name=\"q\" value=\"Mail\"", page);
        Assert.Matches("<option value=\"unread\"[^>]* selected", page);
        Assert.Matches($"<option value=\"{w.Work:D}\"[^>]* selected", page);
        Assert.Contains("value=\"2026-12-11\"", page);

        var bo = await w.H.AddAsync("Bo");
        var alone = await PageAsync(w.H, bo, "/?state=unread");
        Assert.DoesNotContain("name=\"account\"", alone);
        Assert.Contains("class=\"fbar\"", alone);                                 // a filter that finds nothing keeps the bar
        // an account named in the address stays in the form of a person with one
        Assert.Contains($"name=\"account\" value=\"{bo.Account:D}\"", await PageAsync(w.H, bo, $"/?state=unread&account={bo.Account:D}"));
    }

    [Fact]
    public async Task The_live_part_draws_the_same_list_as_the_page()
    {
        await using var w = await StartAsync();
        var query = $"state=unread&account={w.Work:D}&account={w.Mia.Account:D}&from=2026-12-11&to=2026-12-15";
        var page = await PageAsync(w.H, w.Mia, "/?" + query);
        var address = WebUtility.HtmlDecode(Regex.Match(page, "data-src=\"([^\"]+)\"").Groups[1].Value);
        Assert.Equal("/mail/list?place=inbox&" + query, address);
        var part = await PageAsync(w.H, w.Mia, address);

        static string Table(string html)
        {
            var from = html.IndexOf("<div class=\"table-bar\"", StringComparison.Ordinal);
            return html[from..html.IndexOf("</tbody>", from, StringComparison.Ordinal)];
        }
        Assert.Equal(Table(page), Table(part));
        Assert.Equal(["Mail Work", "Mail All", "Mail Unread"], Listed(part));
    }

    [Fact]
    public async Task A_phone_row_reads_subject_then_date_account_and_marks()
    {
        await using var w = await StartAsync();
        var page = await PageAsync(w.H, w.Mia, "/?state=unread&state=starred");
        var from = page.IndexOf("class=\"t-sub-m t-own t-one\"", StringComparison.Ordinal);
        Assert.True(from > 0, "the subject has a line of its own");
        var row = page[from..page.IndexOf("</td>", from, StringComparison.Ordinal)];
        int At(string what) => row.IndexOf(what, StringComparison.Ordinal);
        Assert.True(At("Mail All") > 0 && At("Mail All") < At("class=\"muted\""), "subject, then the first words, on the line that is cut");
        var date = Regex.Match(row, @"\d{1,2}\.? (Dec|Dez)|\d\d:\d\d");
        Assert.True(date.Success && At("class=\"muted\"") < date.Index && date.Index < At("class=\"badge cat-soft fit\"") && At("class=\"badge cat-soft fit\"") < At("#paperclip"), "then date, account, marks: " + row);
    }

    [Fact]
    public void A_long_way_back_loses_its_page_before_its_filters()
    {
        var ids = new[] { Guid.NewGuid() };
        var list = "/?state=unread&account=" + Guid.NewGuid().ToString("D") + "&from=2026-12-01";
        var address = Mail.Places.MailUndoPage.Address(ids, list + "&after=" + new string('a', 200));
        Assert.EndsWith("&next=" + Uri.EscapeDataString(list), address);
    }

    // ---- the cursor and the index, with rows written straight into the cache ----

    private static async Task SeedAsync(ToolHarness h, Person who, Guid account, int rows)
    {
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox') on conflict do nothing", Ct, who.Id, account);
        // three mails share every arrival, so a page may end between them
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            select $1, $2, 'INBOX', n, 'g' || n, 't' || n, 'Ben <ben@example.com>', 'Row ' || n, timestamptz '2026-12-01 00:00:00+00' + make_interval(mins => n / 3), 'x', n % 2 = 0, n % 3 = 0, n % 5 = 0, 10
            from generate_series(1, $3) as n
            """, Ct, who.Id, account, rows);
    }

    [Fact]
    public async Task The_cursor_with_filters_gives_every_mail_exactly_once()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com");
        await SeedAsync(h, mia, mia.Account, 120);
        await SeedAsync(h, mia, work, 120);

        var seen = new List<(Guid, long)>();
        string? after = null;
        do
        {
            var page = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", after, 7, ["unread"], Accounts: [mia.Account, work], From: new DateOnly(2026, 12, 1), To: new DateOnly(2026, 12, 1)))).Value.Items;
            seen.AddRange(page.Items.Select(r => (r.AccountId, r.Uid)));
            after = page.Next;
        }
        while (after is not null && seen.Count <= 240);

        Assert.Equal(120, seen.Count);                                            // half of each account is unread
        Assert.Equal(120, seen.Distinct().Count());
        Assert.All(seen, m => Assert.Equal(1, m.Item2 % 2));
    }

    [Fact]
    public async Task The_list_of_an_owner_with_40000_rows_is_read_by_the_index()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com");
        await SeedAsync(h, mia, mia.Account, 30_000);
        await SeedAsync(h, mia, work, 10_000);
        var data = h.Kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        await data.ExecAsync("analyze mail_header", Ct);
        await data.ExecAsync("analyze mail_sync", Ct);
        await data.ExecAsync("analyze mail_account", Ct);

        var at = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        foreach (var (what, unread, accounts, since, first) in new (string, bool, Guid[]?, DateTimeOffset?, bool)[]
        {
            ("the first page", false, null, null, true),
            ("a later page with every filter", true, [mia.Account, work], new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), false),
        })
        {
            object?[] args = [mia.Id, 51, unread, false, false, "inbox", first, at, work, "INBOX", 100L, accounts, since, since?.AddDays(10)];
            await using var cmd = data.CreateCommand("explain " + ListMail.ListSql);
            foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a ?? DBNull.Value });
            var plan = new System.Text.StringBuilder();
            await using (var reader = await cmd.ExecuteReaderAsync(Ct))
                while (await reader.ReadAsync(Ct)) plan.AppendLine(reader.GetString(0));
            var text = plan.ToString();
            Assert.True(text.Contains("mail_header_list_idx", StringComparison.Ordinal) && !text.Contains("Seq Scan on mail_header", StringComparison.Ordinal), what + ":\n" + text);
        }
    }
}
