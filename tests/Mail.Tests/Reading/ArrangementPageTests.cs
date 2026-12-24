using System.Net;
using Mail.Data.Mailbox;

namespace Mail.Tests.Reading;

/// <summary>Where the reading pane stands: stored for the caller alone, the link leaves <c>pane</c> out of the address, an opened mail stays open, and another person's mail stays "not there". Made-up mail only (SEC-06).</summary>
public sealed class ArrangementPageTests
{
    private const string Ben = "Ben Muster <ben@example.com>";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<MailHeader>> MailsAsync(ReadingKit kit, Reader who, int count)
    {
        var added = Enumerable.Range(0, count).Select(i => who.Server.InThread($"th-{i}", "INBOX", Ben, $"Plan {i:00}", "the words", date: new DateTimeOffset(2026, 12, 20, 12, i, 0, TimeSpan.Zero))).ToList();
        await kit.SyncAsync(who);
        return added;
    }

    private static async Task<HttpResponseMessage> AskAsync(ReadingKit kit, Reader who, string url, string? site = null, string? purpose = null)
    {
        var request = kit.Kit.Get(url, who.Token);
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        if (purpose is not null) request.Headers.Add("Sec-Purpose", purpose);
        return await kit.Kit.Client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task The_choice_is_stored_for_the_caller_alone_and_leaves_the_address()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pane");
        var b = await kit.PersonAsync("Ben Pane", address: "ben.pane@example.com");
        await MailsAsync(kit, a, 1);
        await MailsAsync(kit, b, 1);

        Assert.Contains("split-view two", await kit.PageAsync(a, "/"));
        var chosen = await AskAsync(kit, a, "/?state=unread&pane=below", "same-origin");
        Assert.Equal(HttpStatusCode.SeeOther, chosen.StatusCode);
        Assert.Equal("/?state=unread", chosen.Headers.Location!.ToString());
        Assert.Contains("split-view below", await kit.PageAsync(a, "/"));
        Assert.Contains("split-view two", await kit.PageAsync(b, "/"));

        await AskAsync(kit, a, "/?pane=off", "none");
        Assert.DoesNotContain("split-view", await kit.PageAsync(a, "/"));
    }

    [Theory]
    [InlineData("cross-site", null)]
    [InlineData("same-origin", "prefetch")]
    public async Task Nothing_is_stored_for_another_site_or_a_load_ahead(string site, string? purpose)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pane");
        await MailsAsync(kit, a, 1);

        await AskAsync(kit, a, "/?pane=off", site, purpose);
        Assert.Contains("split-view two", await kit.PageAsync(a, "/"));
        await AskAsync(kit, a, "/?pane=sideways", "same-origin");
        Assert.Contains("split-view two", await kit.PageAsync(a, "/"));
    }

    [Fact]
    public async Task The_switch_beside_a_mail_keeps_it_open_and_a_search_there_goes_to_the_list()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pane");
        var mail = (await MailsAsync(kit, a, 1))[0];
        var open = ReadingKit.Address(a, mail.GmailId);

        var kept = await AskAsync(kit, a, open + "?list=%2F&pane=below", "same-origin");
        Assert.Equal(open, kept.Headers.Location!.ToString().Split('?')[0]);
        Assert.Contains("split-view below", await kit.PageAsync(a, open + "?from=%2F"));

        var searched = await AskAsync(kit, a, open + "?list=%2F&pane=below&q=Plan", "same-origin");
        Assert.Equal("/?q=Plan", searched.Headers.Location!.ToString());
    }

    [Fact]
    public async Task With_the_pane_off_the_pill_leads_to_the_mail_before_and_after()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pane");
        var mails = await MailsAsync(kit, a, 3);
        await AskAsync(kit, a, "/?pane=off", "same-origin");

        var middle = await kit.PageAsync(a, ReadingKit.Address(a, mails[1].GmailId) + "?from=%2F");
        Assert.DoesNotContain("split-side", middle);
        Assert.Contains($"href=\"{ReadingKit.Address(a, mails[2].GmailId)}\"", middle);          // newer: the one before
        Assert.Contains($"href=\"{ReadingKit.Address(a, mails[0].GmailId)}\"", middle);
    }

    [Fact]
    public async Task Another_persons_mail_is_not_there_in_any_arrangement()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pane");
        var b = await kit.PersonAsync("Ben Pane", address: "ben.pane@example.com");
        var mail = (await MailsAsync(kit, a, 1))[0];
        await MailsAsync(kit, b, 1);

        foreach (var pane in new[] { "right", "below", "off" })
        {
            await AskAsync(kit, b, "/?pane=" + pane, "same-origin");
            var response = await AskAsync(kit, b, ReadingKit.Address(a, mail.GmailId) + "?from=%2F");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("Plan 00", await response.Content.ReadAsStringAsync(Ct));
        }
    }
}
