using System.Net;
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
