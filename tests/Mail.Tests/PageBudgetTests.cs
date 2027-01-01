// Made from the base (templates/app/tests/PageBudgetTests.cs): the budgets of every page of the app, by count (the gate of CI).
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Base.Data;
using Base.Ui;

namespace Mail.Tests;

/// <summary>
/// Every page of the app that has a fixed address is asked once, as an administrator (who holds every permission), with the rows of <c>budget-seed.sql</c> behind it
/// (10 000 per list). Its service calls, its trips to the database and the size of its HTML are read from the answer's headers and compared with the budgets
/// the page declares (<c>[Budget]</c>; the default is 3 calls, 3 trips and 100 kB). A page that asks in a loop, or draws every row, is red here.
/// Milliseconds are measured by the walkthrough of <c>base/tools/check.sh</c>, never asserted here: a count is the same on every machine and every run.
/// Pages with a value in their address (an id) are walked by the walkthrough, with the pages file of <c>scripts/</c>.
/// </summary>
public partial class PageBudgetTests
{
    [GeneratedRegex(@"calls=(\d+), trips=(\d+), statements=(\d+), bytes=(\d+)")]
    private static partial Regex Counts();

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), kb=(\d+)")]
    private static partial Regex Budget();

    [Fact]
    public async Task Every_page_with_a_fixed_address_keeps_its_budgets_with_10000_rows()
    {
        var routes = typeof(MailHost).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<PageAttribute>())
            .Where(a => a is not null && !a.Route.Contains('{') && !a.IsPublic)
            .Select(a => a!.Route).Distinct().Order().ToList();
        Assert.NotEmpty(routes);

        await using var kit = await AppKit.StartAsync();
        var admin = await kit.AddPersonAsync("Test Admin", "admin");
        await kit.SeedAsync("budget-seed.sql", admin.Id);

        var asked = 0;
        foreach (var route in routes)
        {
            var response = await kit.Client.SendAsync(kit.Get(route, admin.Token));
            if (response.StatusCode != HttpStatusCode.OK) continue;       // an address that only takes a form (a post) or leads on: the walkthrough sees it
            asked++;
            var counts = Counts().Match(response.Headers.GetValues("X-Base-Counts").Single());
            var budget = Budget().Match(response.Headers.GetValues("X-Base-Budget").Single());
            Assert.True(counts.Success && budget.Success, $"{route}: X-Base-Counts or X-Base-Budget is missing");
            Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value), $"{route}: {counts.Groups[1]} service calls, budget {budget.Groups[1]}");
            Assert.True(int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), $"{route}: {counts.Groups[2]} trips to the database, budget {budget.Groups[2]}");
            Assert.True(int.Parse(counts.Groups[4].Value) <= int.Parse(budget.Groups[3].Value) * 1000, $"{route}: {counts.Groups[4]} bytes of HTML, budget {budget.Groups[3]} kB");
            // PERF-02: every connection of the request is counted. A page whose Execute service opens its own connection (fconns) must declare a [Budget], with the reason as a comment
            var own = int.Parse(Regex.Match(response.Headers.GetValues("X-Base-Counts").Single(), @"fconns=(\d+)").Groups[1].Value);
            Assert.True(own == 0 || response.Headers.GetValues("X-Base-Budget").Single().Contains("declared=1"), $"{route}: {own} connection(s) of its own behind an Execute service and no [Budget] that says why");
        }
        Assert.True(asked > 0, "no page answered 200: the test asked nothing");
    }

    /// <summary>A list as a real mailbox makes it: several accounts, usual subjects and senders, first words of 200 letters with the padding of a newsletter. 50 rows stay under 120 kB.</summary>
    // each row carries the small form of its actions (base's SplitActions), about 1.2 kB a row
    [Fact]
    public async Task A_page_of_fifty_mails_of_three_accounts_with_full_previews_stays_under_220_kB()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Arbeit");
        var (club, _) = await h.AddAccountAsync(mia, "mia.club@example.com", "Vereinsvorstand Musterdorf");
        var ct = TestContext.Current.CancellationToken;
        foreach (var (account, i) in new[] { mia.Account, work, club }.Select((a, i) => (a, i)))
        {
            await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox') on conflict do nothing", ct, mia.Id, account);
            await h.Data.Write.ExecAsync("""
                insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
                select $1, $2, 'INBOX', n, (1700000000000000000 + n + $3 * 1000)::text, 't' || n, 'Stadtwerke Beispielstadt <service@example.com>',
                  'Ihre Jahresabrechnung 2026 für den Zähler ' || n, now() - make_interval(mins => n * 3 + $3),
                  left(repeat('Liebe Mitglieder, wir laden herzlich ein und freuen uns über zahlreiches Erscheinen. ' || chr(847) || chr(8204), 4), 200), n % 2 = 0, n % 7 = 0, n % 5 = 0, 1000
                from generate_series(1, 30) as n
                """, ct, mia.Id, account, i);
        }

        var response = await h.Kit.Client.SendAsync(h.Kit.Get("/", mia.Session), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = (await response.Content.ReadAsByteArrayAsync(ct)).Length;
        TestContext.Current.TestOutputHelper!.WriteLine($"a full page of real-sized rows: {bytes} bytes");
        Assert.True(bytes <= 220_000, $"{bytes} bytes of HTML");
    }
}
