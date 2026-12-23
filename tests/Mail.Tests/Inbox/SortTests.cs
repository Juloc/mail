using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Places;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Inbox;

/// <summary>Every list sorts by its headers (the owner's fault 4 of 23 Dec): sender, subject, account, date. Made-up mail only (SEC-06).</summary>
public sealed partial class SortTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("class=\"t-sort\" href=\"([^\"]+)\"")]
    private static partial Regex Headers();

    // 90 mails in two accounts: few words for each column, so ties are many; arrivals in threes
    private static async Task<(ToolHarness H, Person Mia, Guid Work)> SeededAsync()
    {
        var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "arbeit");
        foreach (var (account, offset) in new[] { (mia.Account, 0), (work, 1000) })
        {
            await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox') on conflict do nothing", Ct, mia.Id, account);
            await h.Data.Write.ExecAsync("""
                insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
                select $1, $2, 'INBOX', n, 'g' || (n + $4), 't' || n,
                  (array['Ben Muster <ben@example.com>', '"anna muster" <anna@example.com>', 'zoe@example.com', '<carl@example.com>', 'Ärzte Haus <praxis@example.com>'])[1 + n % 5],
                  (array['Rechnung', 'angebot', 'Zahlung', '', 'Angebot'])[1 + n % 5 ] || ' ' || (n % 4), timestamptz '2026-12-01 00:00:00+00' + make_interval(mins => (n + $4 / 1000) / 3), 'x', n % 2 = 0, n % 3 = 0, false, 10
                from generate_series(1, $3) as n
                """, Ct, mia.Id, account, 45, offset);
        }
        return (h, mia, work);
    }

    private static async Task<List<MailRow>> AllAsync(ToolHarness h, Person who, MailQuery query)
    {
        var rows = new List<MailRow>();
        string? after = null;
        do
        {
            var page = (await h.RunAsync(who, h.Svc<ListMail>(), query with { After = after, Limit = 7 })).Value.Items;
            rows.AddRange(page.Items);
            after = page.Next;
        }
        while (after is not null && rows.Count <= 200);
        return rows;
    }

    private static string Word(MailRow r, string sort) => (sort == MailSort.From ? SenderName.Of(r.From) : sort == MailSort.Subject ? r.Subject : r.AccountName).ToLowerInvariant();

    [Theory]
    [InlineData(MailSort.Date)]
    [InlineData(MailSort.From)]
    [InlineData(MailSort.Subject)]
    [InlineData(MailSort.Account)]
    public async Task The_cursor_gives_every_mail_once_in_every_order_both_ways_and_with_filters(string sort)
    {
        var (h, mia, work) = await SeededAsync();
        await using var _ = h;
        foreach (var ascending in new[] { true, false })
        foreach (var unread in new[] { false, true })
        {
            var query = new MailQuery("inbox", States: unread ? ["unread"] : [], Accounts: [mia.Account, work], Sort: sort, Ascending: ascending);
            var rows = await AllAsync(h, mia, query);
            var newest = await AllAsync(h, mia, new MailQuery("inbox", States: query.States, Accounts: query.Accounts));

            Assert.Equal(unread ? 46 : 90, rows.Count);
            Assert.Equal(rows.Count, rows.Select(r => (r.AccountId, r.Uid)).Distinct().Count());
            // the same mails as the list without an order, in the order asked: by the word, ties newest first
            Assert.Equal(newest.Select(r => (r.AccountId, r.Uid)).Order(), rows.Select(r => (r.AccountId, r.Uid)).Order());
            if (sort == MailSort.Date)
            {
                var expected = newest.Select(r => (r.AccountId, r.Uid)).ToList();
                if (ascending) expected.Reverse();
                Assert.Equal(expected, rows.Select(r => (r.AccountId, r.Uid)));
                continue;
            }
            // the words stand as the database orders words (an umlaut beside its letter)
            var ordered = await h.Data.Write.QueryAsync("select w from unnest($1::text[]) as w order by w", static r => r.GetString(0), Ct, [rows.Select(r => Word(r, sort)).Distinct().ToArray()]);
            var place = ordered.Select((w, i) => (w, i)).ToDictionary(x => x.w, x => x.i);
            for (var i = 1; i < rows.Count; i++)
            {
                var order = place[Word(rows[i - 1], sort)].CompareTo(place[Word(rows[i], sort)]);
                Assert.True(ascending ? order <= 0 : order >= 0, $"{sort} {ascending}: '{Word(rows[i - 1], sort)}' before '{Word(rows[i], sort)}'");
                if (order == 0) Assert.True((rows[i - 1].Arrived ?? rows[i - 1].Date) >= (rows[i].Arrived ?? rows[i].Date), "ties newest first");
            }
        }
    }

    [Fact]
    public async Task A_cursor_of_another_order_starts_the_list_at_its_top()
    {
        var (h, mia, _) = await SeededAsync();
        await using var x = h;
        var first = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", Limit: 7))).Value.Items;
        var other = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", first.Next, 7, Sort: MailSort.From, Ascending: true))).Value.Items;
        var top = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", Limit: 7, Sort: MailSort.From, Ascending: true))).Value.Items;
        Assert.Equal(top.Items.Select(r => (r.AccountId, r.Uid)), other.Items.Select(r => (r.AccountId, r.Uid)));
    }

    private static async Task<List<string>> LinksAsync(ToolHarness h, Person who, string url)
    {
        var response = await h.Kit.Client.SendAsync(h.Kit.Get(url, who.Session), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. Headers().Matches(await response.Content.ReadAsStringAsync(Ct)).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))];
    }

    private static ListChoice Read(string link)
    {
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Split('?', 2) is [_, var q] ? q : "");
        return ListChoice.Read(n => query.TryGetValue(n, out var v) ? v.FirstOrDefault() : null, n => query.TryGetValue(n, out var v) ? v.OfType<string>() : []);
    }

    [Fact]
    public async Task The_headers_link_the_first_click_ascending_for_words_and_newest_first_for_the_date_and_again_the_other_way()
    {
        var (h, mia, _) = await SeededAsync();
        await using var x = h;
        foreach (var path in new[] { "/", "/sent", "/drafts", "/starred", "/trash" })
        {
            var links = await LinksAsync(h, mia, path + "?state=unread");
            if (links.Count == 0) continue;          // an empty place draws no table
            Assert.Equal(4, links.Count);
            Assert.All(links, l => Assert.Contains("state=unread", l));
            // sender, subject, account: ascending at the first click; the date is the order now, so its click turns it round
            Assert.Equal((MailSort.From, true), (Read(links[0]).Sort, Read(links[0]).Ascending));
            Assert.Equal((MailSort.Subject, true), (Read(links[1]).Sort, Read(links[1]).Ascending));
            Assert.Equal((MailSort.Account, true), (Read(links[2]).Sort, Read(links[2]).Ascending));
            Assert.Equal((MailSort.Date, true), (Read(links[3]).Sort, Read(links[3]).Ascending));
        }

        var bySender = await LinksAsync(h, mia, "/?sort=from&dir=asc");
        Assert.Equal((MailSort.From, false), (Read(bySender[0]).Sort, Read(bySender[0]).Ascending));          // again: the other way
        Assert.Equal((MailSort.Date, false), (Read(bySender[3]).Sort, Read(bySender[3]).Ascending));          // the date's first click: newest first

        var turned = await LinksAsync(h, mia, "/?sort=date&dir=asc");
        Assert.Equal((MailSort.Date, false), (Read(turned[3]).Sort, Read(turned[3]).Ascending));
    }

    [Fact]
    public async Task The_order_stands_in_the_live_part_the_row_links_and_the_list_beside_a_mail()
    {
        var (h, mia, _) = await SeededAsync();
        await using var x = h;
        var page = WebUtility.HtmlDecode(await (await h.Kit.Client.SendAsync(h.Kit.Get("/?sort=subject&dir=desc", mia.Session), Ct)).Content.ReadAsStringAsync(Ct));
        Assert.Contains("/mail/list?place=inbox&size=50&sort=subject&dir=desc", page);
        var from = Uri.EscapeDataString("/?sort=subject&dir=desc");
        Assert.Contains("?from=" + from, page);

        var rows = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", Sort: MailSort.Subject))).Value.Items.Items;
        var beside = WebUtility.HtmlDecode(await (await h.Kit.Client.SendAsync(h.Kit.Get($"/mail/beside?account={rows[0].AccountId:D}&id={rows[0].GmailId}&from={from}", mia.Session), Ct)).Content.ReadAsStringAsync(Ct));
        var at = rows.Take(5).Select(r => beside.IndexOf("/" + r.GmailId + "?from", StringComparison.Ordinal)).ToList();
        Assert.All(at, i => Assert.True(i >= 0));
        Assert.Equal(at.Order(), at);

        // the filter bar keeps the order, and another person sees nothing of this one
        Assert.Contains("name=\"sort\" value=\"subject\"", page);
        var other = await h.AddAsync("Olga");
        var none = await (await h.Kit.Client.SendAsync(h.Kit.Get("/?sort=subject&dir=asc", other.Session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("Rechnung", none);
    }

    [Fact]
    public async Task Made_up_words_in_the_address_are_the_default_order()
    {
        Assert.True(Read("/?sort=size&dir=sideways").DefaultOrder);
        Assert.True(Read("/?sort=subject%27%3B--").DefaultOrder);
        Assert.True(Read("/?sort=date&dir=asc&newest=1").DefaultOrder);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task With_38573_rows_every_order_is_quick_and_its_plan_is_written_down()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox') on conflict do nothing", Ct, mia.Id, mia.Account);
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            select $1, $2, 'INBOX', n, 'g' || n, 't' || n, 'Sender ' || (n % 800) || ' <s' || (n % 800) || '@example.com>', 'Subject ' || (n * 7919 % 38573), timestamptz '2025-01-01' + make_interval(mins => n),
              'A made-up snippet of mail number ' || n, n % 2 = 0, n % 7 = 0, n % 5 = 0, 1000
            from generate_series(1, 38573) as n
            """, Ct, mia.Id, mia.Account);
        var data = h.Kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        await data.ExecAsync("analyze mail_header", Ct);

        foreach (var sort in MailSort.All)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var page = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", Sort: sort, Ascending: true))).Value.Items;
            var next = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox", page.Next, Sort: sort, Ascending: true))).Value.Items;
            watch.Stop();
            Assert.Equal(50, next.Items.Count);

            object?[] args = [mia.Id, 51, false, false, false, "inbox", true, DateTimeOffset.UnixEpoch, Guid.Empty, "", 0L, null, null, null];
            await using var cmd = data.CreateCommand("explain analyze " + ListMail.Sql(sort, true));
            foreach (var a in sort == MailSort.Date ? args : [.. args, ""]) cmd.Parameters.Add(new NpgsqlParameter { Value = a ?? DBNull.Value });
            if (cmd.Parameters[11].Value is DBNull) cmd.Parameters[11].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid;
            var plan = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync(Ct))
                while (await reader.ReadAsync(Ct)) plan.Add(reader.GetString(0));
            TestContext.Current.TestOutputHelper!.WriteLine($"--- {sort}: two pages {watch.ElapsedMilliseconds} ms\n" + string.Join('\n', plan));
            var file = Environment.GetEnvironmentVariable("MAIL_PLAN_FILE");
            if (file is not null) await File.AppendAllTextAsync(file, $"--- {sort}: two pages {watch.ElapsedMilliseconds} ms\n" + string.Join('\n', plan) + "\n", Ct);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{sort}: {watch.ElapsedMilliseconds} ms");
        }
    }
}
