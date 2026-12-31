using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Base.Accounts;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Mailboxes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Mailboxes;

/// <summary>A mailbox probe a test controls: it answers with a number of unread mails, or refuses with a code, and writes down what it was asked (never shown in an answer).</summary>
internal sealed class FakeProbe : IMailboxProbe
{
    public string? Refuse { get; set; }
    public int Unread { get; set; } = 3;
    public List<(string Address, string Password)> Asked { get; } = [];

    public List<MailAccount> Opened { get; } = [];

    public Task<int> UnreadAsync(MailAccount mailbox, string password, CancellationToken ct)
    {
        Opened.Add(mailbox);
        Asked.Add((mailbox.Address, password));
        return Refuse is { } code ? Task.FromException<int>(new MailServerException(code, "refused")) : Task.FromResult(Unread);
    }
}

/// <summary>R3: the page where a person connects a Gmail account: the password sealed and never given back, a wrong password saves nothing, nobody reaches another person's account, never a tool, "Trennen" removes the cache.</summary>
public sealed partial class MailboxTests
{
    private const string Secret = "abcdwxyzabcdwxyz";      // a made-up app password
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<(AppKit Kit, FakeProbe Probe)> StartAsync()
    {
        var probe = new FakeProbe();
        return (await AppKit.StartAsync(services: s => s.AddSingleton<IMailboxProbe>(probe)), probe);
    }

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    /// <summary>What the browser does: opens the dialog's page (for the token of its form) and posts the form with the press of the button (<c>_confirms</c>).</summary>
    private static async Task<HttpResponseMessage> PostAsync(AppKit kit, string session, string url, Dictionary<string, string> fields, string? get = null, bool pressed = true)
    {
        var page = await kit.Client.SendAsync(kit.Get(get ?? url, session), Ct);
        var token = TokenPattern().Match(await page.Content.ReadAsStringAsync(Ct)).Groups[1].Value;
        Assert.NotEmpty(token);
        var all = new Dictionary<string, string>(fields) { ["_token"] = token };
        if (pressed) all["_confirms"] = SaveMailbox.Purpose;
        var request = kit.Get(url, session);
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(all) };
        post.Headers.Add("Cookie", request.Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await kit.Client.SendAsync(post, Ct);
    }

    private static Dictionary<string, string> Form(string name = "Privat", string address = "anna@example.com", string password = Secret, string act = "save", string cleanup = "off") =>
        new() { ["name"] = name, ["address"] = address, ["password"] = password, ["act"] = act, ["cleanup"] = cleanup };

    private static async Task<string> Text(AppKit kit, string session, string url) => await (await kit.Client.SendAsync(kit.Get(url, session), Ct)).Content.ReadAsStringAsync(Ct);

    [Fact]
    public async Task A_new_mailbox_shows_both_steps_at_google_before_the_password_and_an_edit_only_the_app_password()
    {
        var (kit, _) = await StartAsync();
        await using var _k = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-steps", "member");
        var html = System.Net.WebUtility.HtmlDecode(await Text(kit, session, "/settings/mailboxes/new"));
        var order = new[] { "name=\"address\"", "https://myaccount.google.com/signinoptions/twosv", "https://myaccount.google.com/apppasswords", "ist für Ihr Konto nicht verfügbar", "type=\"password\"", "name=\"cleanup\"" }
            .Select(s => html.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        var account = await kit.AddAccountAsync(owner, "steps@example.com", "Schritte");
        var edit = await Text(kit, session, $"/settings/mailboxes/{account.Id}");
        Assert.Contains("https://myaccount.google.com/apppasswords", edit);
        Assert.DoesNotContain("twosv", edit);
    }

    [Fact]
    public async Task The_mailboxes_are_found_from_the_menu_from_the_settings_and_on_a_phone()
    {
        var (kit, _) = await StartAsync();
        await using var _k = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-ways", "member");
        var account = await kit.AddAccountAsync(owner, "ways@example.com", "Wege");
        const string Href = "href=\"/settings/mailboxes\"";
        // wide: a key beside "Konten" in the side menu of every page; then an area of the settings menu, which stands beside every settings page (a computer goes from /settings to /account)
        var side = Regex.Match(await Text(kit, session, "/"), "<aside class=\"side\".*?</aside>", RegexOptions.Singleline).Value;
        Assert.Contains(Href, Regex.Match(side, "<div class=\"nav-label with-key\">.*?</div>", RegexOptions.Singleline).Value);
        var menu = Regex.Match(await Text(kit, session, "/account"), "<aside class=\"side\".*?</aside>", RegexOptions.Singleline).Value;
        Assert.Contains(Href, menu);
        // a phone: the list of the settings, and the page of the accounts
        Assert.Contains(Href, Regex.Match(await Text(kit, session, "/settings"), "<main.*</main>", RegexOptions.Singleline).Value);
        Assert.Contains(Href, await Text(kit, session, "/accounts"));
        // the page has the list with the way to change one, and "connect" in its bar
        var page = await Text(kit, session, "/settings/mailboxes");
        Assert.Contains("ways@example.com", page);
        Assert.Contains($"/settings/mailboxes/{account.Id}", page);
        Assert.Contains("href=\"/settings/mailboxes/new\"", page);
        Assert.Contains($"/settings/mailboxes/{account.Id}/remove", page);          // "Trennen" stands in the row's menu already
        Assert.Contains($"/settings/mailboxes/{account.Id}/remove", await Text(kit, session, $"/settings/mailboxes/{account.Id}"));
        // whose it becomes is said before anything is typed, and the question names the mailbox in the tab, the heading and the dialog
        Assert.Contains("Für anna-ways", System.Net.WebUtility.HtmlDecode(await Text(kit, session, "/settings/mailboxes/new")));
        var question = System.Net.WebUtility.HtmlDecode(await Text(kit, session, $"/settings/mailboxes/{account.Id}/remove"));
        Assert.DoesNotContain("{name}", question);
        Assert.Matches("<title>[^<]*Postfach „Wege“ trennen[?]", question);
    }

    [Fact]
    public async Task Saving_checks_first_stores_the_password_sealed_and_never_gives_it_back()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-save", "member");

        var response = await PostAsync(kit, session, "/settings/mailboxes/new", Form());
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(("anna@example.com", Secret), Assert.Single(probe.Asked));          // opened with the typed address and password before it was saved

        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var account = Assert.Single(await store.ListAsync(owner, Ct));
        Assert.Equal(("Privat", "anna@example.com", "imap.gmail.com", 993, "smtp.gmail.com", 465), (account.Name, account.Address, account.ImapHost, account.ImapPort, account.SmtpHost, account.SmtpPort));
        Assert.NotNull(account.CheckedAt);

        var db = kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        var raw = (await db.QueryAsync("select mail_account::text, secret from mail_account where id = $1", r => (Text: r.GetString(0), Secret: r.GetFieldValue<byte[]>(1)), Ct, account.Id)).Single();
        Assert.DoesNotContain(Secret, raw.Text);
        Assert.Equal(Secret, kit.App.Services.GetRequiredService<SecretBox>().Decrypt(raw.Secret, account.Id));         // sealed, bound to the account

        // no page, no dialog and no answer shows the password, and the password field is empty on every visit
        foreach (var url in new[] { "/settings", "/settings/mailboxes", $"/settings/mailboxes/{account.Id}", "/settings/mailboxes/new", $"/settings/mailboxes/{account.Id}/remove" })
        {
            var html = await Text(kit, session, url);
            Assert.DoesNotContain(Secret, html);
        }
        Assert.Contains("type=\"password\"", await Text(kit, session, $"/settings/mailboxes/{account.Id}"));
        Assert.Contains("Privat", await Text(kit, session, "/settings/mailboxes"));
    }

    [Fact]
    public async Task The_mailbox_list_shows_the_last_sync_once_the_account_has_one_and_the_check_before()
    {
        var (kit, _) = await StartAsync();
        await using var _k = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-synced", "member");
        var account = await kit.AddAccountAsync(owner, "sync@example.com", "Abgleich");
        var db = kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        var before = await Text(kit, session, "/settings/mailboxes");
        Assert.DoesNotContain("abgeglichen", before);

        await db.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread, synced_at) values ($1, $2, 'INBOX', 'Posteingang', 'inbox', 0, $3), ($1, $2, 'Familie', 'Familie', 'label', 0, $4)",
            Ct, owner, account.Id, new DateTimeOffset(2020, 3, 4, 5, 6, 0, TimeSpan.Zero), DateTimeOffset.UtcNow.AddMinutes(-1));
        var stored = (await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct)).Single();
        Assert.True(stored.SyncedAt > DateTimeOffset.UtcNow.AddMinutes(-2));                      // the newest of the account's folders
        Assert.Contains("abgeglichen", await Text(kit, session, "/settings/mailboxes"));
    }

    [Fact]
    public async Task A_wrong_password_saves_nothing_and_says_why_without_naming_the_password()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-wrong", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();

        foreach (var (code, word) in new[] { ("mail.auth_failed", "App-Passwort"), ("mail.imap_disabled", "IMAP"), ("mail.unreachable", "nicht erreichbar") })
        {
            probe.Refuse = code;
            var response = await PostAsync(kit, session, "/settings/mailboxes/new", Form());
            var html = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains(word, html);
            Assert.DoesNotContain(Secret, html);
            Assert.Empty(await store.ListAsync(owner, Ct));
        }

        // a typo in an edit changes nothing either
        probe.Refuse = null;
        var saved = await kit.AddAccountAsync(owner, "keep@example.com", "Behalten");
        probe.Refuse = "mail.auth_failed";
        await PostAsync(kit, session, $"/settings/mailboxes/{saved.Id}", Form(name: "Neu", address: "keep@example.com", password: "typo-typo-typo-1"));
        Assert.Equal("Behalten", (await store.GetAsync(owner, saved.Id, Ct))!.Name);
    }

    [Fact]
    public async Task A_good_check_saves_the_mailbox_at_once_and_goes_to_the_settings()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-check", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        probe.Unread = 7;

        // the button "Prüfen" is the confirmation of the form too (_confirms), so the step-up is met and the account is stored
        var response = await PostAsync(kit, session, "/settings/mailboxes/new", Form(act: "check"));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/settings/mailboxes", response.Headers.Location?.OriginalString);
        var account = Assert.Single(await store.ListAsync(owner, Ct));
        Assert.Equal(("Privat", "anna@example.com"), (account.Name, account.Address));
        Assert.NotNull(account.CheckedAt);
    }

    [Fact]
    public async Task A_failing_check_saves_nothing_and_shows_the_form_with_what_was_typed()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-badcheck", "member");
        probe.Refuse = "mailbox.auth_failed";

        var response = await PostAsync(kit, session, "/settings/mailboxes/new", Form(name: "Mein Postfach", address: "typed@example.com", act: "check"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Mein Postfach", html);
        Assert.Contains("typed@example.com", html);
        Assert.Empty(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
    }

    [Fact]
    public async Task The_form_saves_the_cleanup_level_refuses_other_values_and_keeps_the_chosen_one_after_a_failed_check()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-level", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();

        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(kit, session, "/settings/mailboxes/new", Form(cleanup: "review"))).StatusCode);
        var account = Assert.Single(await store.ListAsync(owner, Ct));
        Assert.Equal("review", account.Cleanup);
        Assert.Contains("value=\"review\" selected", await Text(kit, session, $"/settings/mailboxes/{account.Id}"));        // the edit dialog shows the saved level

        // a value that is none of the three is refused and changes nothing
        var bad = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(cleanup: "everything"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal("review", (await store.GetAsync(owner, account.Id, Ct))!.Cleanup);

        // a failing check shows the form again with the chosen level (not the saved one) kept
        probe.Refuse = "mailbox.auth_failed";
        var failed = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(cleanup: "auto", act: "check"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        var html = await failed.Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"auto\" selected", html);
        Assert.DoesNotContain("value=\"review\" selected", html);
        Assert.Equal("review", (await store.GetAsync(owner, account.Id, Ct))!.Cleanup);
    }

    [Fact]
    public async Task On_edit_an_empty_password_keeps_the_old_one_and_a_new_one_replaces_it()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-edit", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var box = kit.App.Services.GetRequiredService<SecretBox>();
        var account = await kit.AddAccountAsync(owner, "anna@example.com");

        var kept = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(name: "Umbenannt", password: ""));
        Assert.Equal(HttpStatusCode.SeeOther, kept.StatusCode);
        Assert.Equal("Umbenannt", (await store.GetAsync(owner, account.Id, Ct))!.Name);
        Assert.Equal(AccountKit.Password, box.Decrypt((await store.GetSealedAsync(owner, account.Id, Ct))!.Secret, account.Id));

        await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(name: "Umbenannt", password: "abcd efgh ijkl mnop"));
        Assert.Equal("abcdefghijklmnop", box.Decrypt((await store.GetSealedAsync(owner, account.Id, Ct))!.Secret, account.Id));        // the spaces Google shows are dropped
        Assert.Equal("abcdefghijklmnop", probe.Asked.Last().Password);
    }

    [Fact]
    public async Task A_save_that_changes_neither_address_nor_password_does_not_ask_gmail_and_keeps_the_check_time()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-level", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var account = await kit.AddAccountAsync(owner, "anna@example.com");
        var before = (await store.GetAsync(owner, account.Id, Ct))!.CheckedAt;
        probe.Refuse = "mail.auth_failed";          // Gmail would refuse: a save that asked it would fail

        var saved = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(password: "", cleanup: "auto"));
        Assert.Equal(HttpStatusCode.SeeOther, saved.StatusCode);
        Assert.Empty(probe.Asked);
        var now = (await store.GetAsync(owner, account.Id, Ct))!;
        Assert.Equal("auto", now.Cleanup);
        Assert.Equal(before, now.CheckedAt);

        var moved = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(address: "anna.neu@example.com", password: "", cleanup: "auto"));
        Assert.Single(probe.Asked);                  // another address is asked about first
        Assert.NotEqual(HttpStatusCode.SeeOther, moved.StatusCode);
    }

    [Fact]
    public async Task Another_person_cannot_see_edit_check_or_remove_the_account()
    {
        var (kit, probe) = await StartAsync();
        await using var _ = kit;
        var (owner, _) = await kit.AddPersonAsync("anna-own", "member");
        var (stranger, session) = await kit.AddPersonAsync("ben-other", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var account = await kit.AddAccountAsync(owner, "anna@example.com");

        Assert.DoesNotContain("anna@example.com", await Text(kit, session, "/settings/mailboxes"));
        foreach (var url in new[] { $"/settings/mailboxes/{account.Id}", $"/settings/mailboxes/{account.Id}/remove" })
            Assert.Equal(HttpStatusCode.NotFound, (await kit.Client.SendAsync(kit.Get(url, session), Ct)).StatusCode);

        // the posts need a page to take the token from: the stranger's own page of a new account stands in, the address of the post is the other person's
        foreach (var act in new[] { "save", "check" })
        {
            var edit = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}", Form(name: "Gekapert", act: act), get: "/settings/mailboxes/new");
            Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        }
        var remove = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}/remove", [], get: "/settings/mailboxes/new", pressed: false);
        Assert.NotEqual(HttpStatusCode.OK, remove.StatusCode);
        Assert.Empty(probe.Asked);
        var kept = await store.GetAsync(owner, account.Id, Ct);
        Assert.Equal("Privat", kept!.Name);
        Assert.Empty(await store.ListAsync(stranger, Ct));
    }

    [Fact]
    public async Task The_services_that_take_a_password_or_list_the_settings_are_never_tools_and_the_saving_asks_for_the_press_of_its_button()
    {
        var (kit, _) = await StartAsync();
        await using var __ = kit;
        foreach (var type in new[] { typeof(SaveMailbox), typeof(CheckMailboxForm), typeof(ListMailboxes), typeof(ReadMailbox) })
        {
            Assert.NotNull(type.GetCustomAttribute<NoToolAttribute>(false));
            Assert.Null(type.GetCustomAttribute<ToolAttribute>(false));
        }
        var save = kit.App.Services.GetRequiredService<SaveMailbox>();
        Assert.Equal(SaveMailbox.Purpose, save.Info.StepUp);
        Assert.True(save.Info.Secret);
        Assert.NotNull(ToolMarks.NeverBecause(typeof(SaveMailbox), save.Info));

        // without the press of the button nothing is saved: the same page asks "Really?" (base 2.0.1-dev.26, decision 762). Its form carries the post's values back to the
        // person who typed them, the app password too, so the answer must never be stored (no-store); nothing is written to the database before the press.
        var (owner, session) = await kit.AddPersonAsync("anna-press", "member");
        var response = await PostAsync(kit, session, "/settings/mailboxes/new", Form(), pressed: false);
        Assert.Empty(await kit.App.Services.GetRequiredService<AccountStore>().ListAsync(owner, Ct));
        Assert.Contains(StepUpRule.ButtonField, await response.Content.ReadAsStringAsync(Ct));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
    }

    [Fact]
    public async Task Remove_deletes_the_account_and_its_cache_rows_and_names_it_in_the_question()
    {
        var (kit, _) = await StartAsync();
        await using var _ = kit;
        var (owner, session) = await kit.AddPersonAsync("anna-remove", "member");
        var account = await kit.AddAccountAsync(owner, "anna@example.com");
        var other = await kit.AddAccountAsync(owner, "work@example.com", "Arbeit");
        var db = kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        await db.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread) values ($1, $2, 'INBOX', 'Posteingang', 'inbox', 1), ($1, $3, 'INBOX', 'Posteingang', 'inbox', 1)", Ct, owner, account.Id, other.Id);

        var question = await Text(kit, session, $"/settings/mailboxes/{account.Id}/remove");
        Assert.Contains("Postfach „Privat“ trennen?", question);
        Assert.Contains("Mail vergisst dieses Postfach. Beim Anbieter bleibt alles.", question);
        Assert.Contains("Trennen", question);

        var done = await PostAsync(kit, session, $"/settings/mailboxes/{account.Id}/remove", [], pressed: false);
        Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
        Assert.Equal(0, await db.ScalarAsync<long>("select count(*) from mail_account where id = $1", Ct, account.Id));
        Assert.Equal(0, await db.ScalarAsync<long>("select count(*) from mail_sync where account_id = $1", Ct, account.Id));
        Assert.Equal(1, await db.ScalarAsync<long>("select count(*) from mail_sync where account_id = $1", Ct, other.Id));
    }

    [Fact]
    public async Task The_connection_goes_through_the_outside_address_check_so_no_internal_address_is_reached()
    {
        var account = new MailAccount(Guid.Empty, Guid.Empty, "", "me@example.com", "127.0.0.1", 9, "127.0.0.1", 9, null);
        var e = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(account, "throwaway", null, Ct));
        Assert.Equal("mail.unreachable", e.Code);
        Assert.IsType<Base.Web.Net.OutboundRefusedException>(e.InnerException);          // refused by the base before any socket was opened
        var name = account with { ImapHost = "localhost" };
        Assert.IsType<Base.Web.Net.OutboundRefusedException>((await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(name, "throwaway", null, Ct))).InnerException);
    }
}
