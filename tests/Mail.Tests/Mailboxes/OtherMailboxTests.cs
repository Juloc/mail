using System.Net;
using System.Text.RegularExpressions;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Mailboxes;

/// <summary>A finder that answers what the test says and writes down what it was asked.</summary>
internal sealed class FakeFinder : IServerFinder
{
    public FoundServers Found { get; set; } = new("imap.example.com", 143, "smtp.example.com", 587);
    public List<string> Asked { get; } = [];

    public Task<FoundServers> FindAsync(string address, CancellationToken ct)
    {
        Asked.Add(address);
        return Task.FromResult(Found);
    }
}

/// <summary>The settings page of a mailbox at another server: saved with its servers after the check, the servers looked up, no server inward, and a stored password only where it was typed for.</summary>
public sealed partial class MailboxTests
{
    private const string NewOther = "/settings/mailboxes/new?kind=other";

    private static async Task<(AppKit Kit, FakeProbe Probe, FakeFinder Finder)> StartOtherAsync()
    {
        var (probe, finder) = (new FakeProbe(), new FakeFinder());
        return (await AppKit.StartAsync(services: s => { s.AddSingleton<IMailboxProbe>(probe); s.AddSingleton<IServerFinder>(finder); }), probe, finder);
    }

    private static Dictionary<string, string> Other(string imap = "imap.example.com", string smtp = "smtp.example.com", string password = "made up secret", string act = "save") =>
        new()
        {
            ["name"] = "Netz", ["address"] = "anna@example.com", ["password"] = password, ["act"] = act, ["cleanup"] = "off",
            ["imap_host"] = imap, ["imap_port"] = "993", ["smtp_host"] = smtp, ["smtp_port"] = "587", ["user_name"] = "",
        };

    [Fact]
    public async Task A_mailbox_at_another_server_is_checked_and_saved_with_its_servers_and_the_password_as_typed()
    {
        var (kit, probe, finder) = await StartOtherAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-other", "member");

        var response = await PostAsync(kit, session, NewOther, Other(imap: " IMAP.example.com. "));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Empty(finder.Asked);
        var opened = Assert.Single(probe.Opened);
        Assert.Equal((AccountKind.Other, "imap.example.com", 993, MailSecurity.Tls, "smtp.example.com", 587, MailSecurity.StartTls), (opened.Kind, opened.ImapHost, opened.ImapPort, opened.ImapSecurity, opened.SmtpHost, opened.SmtpPort, opened.SmtpSecurity));
        Assert.Equal("made up secret", probe.Asked[0].Password);          // spaces and all
        var saved = Assert.Single(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
        Assert.Equal((AccountKind.Other, "imap.example.com", "smtp.example.com"), (saved.Kind, saved.ImapHost, saved.SmtpHost));
        Assert.DoesNotContain("made up secret", await Text(kit, session, $"/settings/mailboxes/{saved.Id}"));
    }

    [Fact]
    public async Task Empty_servers_are_looked_up_and_shown_before_anything_is_opened_with_the_password()
    {
        var (kit, probe, finder) = await StartOtherAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-find", "member");

        var response = await PostAsync(kit, session, NewOther, Other(imap: "", smtp: ""));

        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"imap.example.com\"", html);
        Assert.Contains("value=\"smtp.example.com\"", html);
        Assert.Contains("value=\"anna@example.com\"", html);
        Assert.DoesNotContain("made up secret", html);
        Assert.Equal(["anna@example.com"], finder.Asked);
        Assert.Empty(probe.Asked);
        Assert.Empty(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
    }

    // the value a field of the page holds, and the chosen one of a choice
    private static string Field(string html, string name) => Regex.Match(html, $"<input[^>]*\\bname=\"{name}\"[^>]*\\bvalue=\"([^\"]*)\"").Groups[1].Value;

    private static string Chosen(string html, string name) =>
        Regex.Match(Regex.Match(html, $"<select[^>]*\\bname=\"{name}\".*?</select>", RegexOptions.Singleline).Value, "value=\"([^\"]*)\"[^>]*\\bselected").Groups[1].Value;

    private static (string, string, string, string) Servers(string html) => (Field(html, "imap_host"), Chosen(html, "imap_port"), Field(html, "smtp_host"), Chosen(html, "smtp_port"));

    private static Dictionary<string, string> Filled(string act = "find") => new(Other(imap: "imap.example.org", smtp: "smtp.example.org", act: act)) { ["imap_port"] = "993", ["smtp_port"] = "465" };

    [Fact]
    public async Task A_lookup_the_person_asks_for_replaces_the_servers_and_ports_that_stand_in_the_fields()
    {
        var (kit, probe, finder) = await StartOtherAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-again", "member");
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(kit, session, NewOther, Filled("save"))).StatusCode);
        var account = Assert.Single(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
        probe.Asked.Clear();

        foreach (var address in new[] { NewOther, $"/settings/mailboxes/{account.Id}" })
        {
            var html = await (await PostAsync(kit, session, address, Filled())).Content.ReadAsStringAsync(Ct);
            Assert.Equal(("imap.example.com", "143", "smtp.example.com", "587"), Servers(html));
            Assert.Contains("Server gefunden.", html);
        }
        Assert.Empty(probe.Asked);
        Assert.Equal(2, finder.Asked.Count);
    }

    [Fact]
    public async Task A_lookup_that_finds_nothing_says_so_and_changes_nothing_and_one_that_finds_half_names_what_is_missing()
    {
        var (kit, _, finder) = await StartOtherAsync();
        await using var __ = kit;
        var (_, session) = await kit.AddPersonAsync("anna-nothing", "member");

        finder.Found = FoundServers.None;
        var none = await (await PostAsync(kit, session, NewOther, Filled())).Content.ReadAsStringAsync(Ct);
        Assert.Equal(("imap.example.org", "993", "smtp.example.org", "465"), Servers(none));
        Assert.Contains("Für diese Adresse nennt die Domain keine Server.", WebUtility.HtmlDecode(none));
        Assert.DoesNotContain("Server gefunden", none);

        finder.Found = new("imap.example.com", 143, "", 465);
        var half = WebUtility.HtmlDecode(await (await PostAsync(kit, session, NewOther, Filled())).Content.ReadAsStringAsync(Ct));
        Assert.Equal(("imap.example.com", "143", "smtp.example.org", "465"), Servers(half));
        Assert.Contains("Nur der Eingangsserver wurde gefunden.", half);

        finder.Found = new("", 993, "smtp.example.com", 587);
        half = WebUtility.HtmlDecode(await (await PostAsync(kit, session, NewOther, Filled())).Content.ReadAsStringAsync(Ct));
        Assert.Equal(("imap.example.org", "993", "smtp.example.com", "587"), Servers(half));
        Assert.Contains("Nur der Ausgangsserver wurde gefunden.", half);
    }

    [Fact]
    public async Task The_password_stands_right_under_the_address_and_the_servers_in_a_second_column()
    {
        var (kit, _, _) = await StartOtherAsync();
        await using var __ = kit;
        var (_, session) = await kit.AddPersonAsync("anna-order", "member");

        var html = await Text(kit, session, NewOther);

        int At(string part) => html.IndexOf(part, StringComparison.Ordinal);
        // the second column begins between the password and the incoming server
        int[] at = [At("name=\"address\""), At("name=\"password\""), html.LastIndexOf("class=\"sheet-col\"", At("name=\"imap_host\""), StringComparison.Ordinal),
            At("name=\"imap_host\""), At("name=\"smtp_host\""), At("value=\"find\""), At("name=\"user_name\"")];
        Assert.DoesNotContain(-1, at);
        Assert.Equal(at.Order(), at);
        Assert.Contains("size-l", html);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("192.0.2.7")]
    [InlineData("mail.lan")]
    public async Task A_server_that_is_no_public_name_is_refused_before_anything_is_opened(string host)
    {
        var (kit, probe, _) = await StartOtherAsync();
        await using var __ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-inward", "member");

        var response = await PostAsync(kit, session, NewOther, Other(imap: host));

        Assert.NotEqual(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Empty(probe.Asked);
        Assert.Empty(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
    }

    [Fact]
    public async Task A_stored_password_never_goes_to_a_server_it_was_not_typed_for()
    {
        var (kit, probe, _) = await StartOtherAsync();
        await using var __ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-moved", "member");
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(kit, session, NewOther, Other())).StatusCode);
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var account = Assert.Single(await store.ListAsync(owner, Ct));
        probe.Asked.Clear();

        foreach (var act in new[] { "check", "save" })
        {
            await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Other(imap: "imap.example.org", password: "", act: act));
            await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Other(smtp: "smtp.example.org", password: "", act: act));
        }

        Assert.Empty(probe.Asked);
        var kept = await store.GetAsync(owner, account.Id, Ct);
        Assert.Equal(("imap.example.com", "smtp.example.com"), (kept!.ImapHost, kept.SmtpHost));
        // the same servers: the stored password is used
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Other(password: "", act: "check"))).StatusCode);
        Assert.Equal("made up secret", Assert.Single(probe.Asked).Password);
    }

    [Fact]
    public async Task A_Gmail_mailbox_keeps_the_servers_of_Google_whatever_is_posted()
    {
        var (kit, _, _) = await StartOtherAsync();
        await using var __ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-gmail", "member");
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(kit, session, "/settings/mailboxes/new", Form())).StatusCode);
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var account = Assert.Single(await store.ListAsync(owner, Ct));

        await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Other(imap: "imap.example.org", smtp: "smtp.example.org", password: ""));

        var kept = await store.GetAsync(owner, account.Id, Ct);
        Assert.Equal((AccountKind.Gmail, "imap.gmail.com", "smtp.gmail.com"), (kept!.Kind, kept.ImapHost, kept.SmtpHost));
    }
}
