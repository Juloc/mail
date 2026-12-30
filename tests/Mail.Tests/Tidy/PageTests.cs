using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>The pages of "Aufräumen": what their posts send to the services, whose mail they show, their budgets and their words in both languages.</summary>
public sealed partial class TidyPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    [GeneratedRegex(@"calls=(\d+), trips=(\d+)")]
    private static partial Regex Counts();

    private static async Task<(HttpStatusCode Status, string Html)> GetAsync(GroupKit k, string url, string? session = null, string? language = null)
    {
        var request = k.Kit.Get(url, session ?? k.Session);
        if (language is not null) request.Headers.Add("Accept-Language", language);
        var answer = await k.Kit.Client.SendAsync(request, Ct);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<HttpResponseMessage> PostAsync(GroupKit k, string url, string? session, params (string Name, string Value)[] fields)
    {
        var (_, html) = await GetAsync(k, "/tidy", session);
        var token = Token().Match(html).Groups[1].Value;
        Assert.NotEmpty(token);
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields.Append(("_token", token)).Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))) };
        post.Headers.Add("Cookie", k.Kit.Get("/", session ?? k.Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await k.Kit.Client.SendAsync(post, Ct);
    }

    private static async Task<GroupKit> WithMailsAsync(Action<IServiceCollection>? more = null)
    {
        var k = await GroupKit.StartAsync(more);
        k.Ai.Choose = subject => subject.Contains("Angebot") ? Groups.Offers : "";
        await k.AddAsync("Shop <shop@example.com>", "Angebot eins");
        await k.AddAsync("Shop <shop@example.com>", "Angebot zwei", days: 80);
        await k.AddAsync("Laden <laden@example.com>", "Angebot drei", days: 90);
        await k.AddAsync("News <news@example.com>", "Rundbrief", unsubscribable: true);
        await k.LookAsync();
        return k;
    }

    private static int Count(GroupsView view, string group) => view.Groups.Single(g => g.Group == group).Count;

    [Fact]
    public async Task The_tiles_show_the_groups_and_the_run_takes_only_what_is_ticked_and_is_taken_back()
    {
        await using var k = await WithMailsAsync();
        var (status, html) = await GetAsync(k, "/tidy");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Abgelaufene Angebote", html);
        Assert.Contains("name=\"g\" value=\"offers\"", html);
        Assert.Contains("name=\"do\" value=\"run\"", html);
        // switched off in the address: the box is not ticked
        var off = (await GetAsync(k, "/tidy?off=offers")).Html;
        Assert.DoesNotContain("name=\"g\" value=\"offers\" checked", off);

        var run = await PostAsync(k, "/tidy", null, ("do", "run"), ("g", Groups.Offers), ("g", "made-up"));
        Assert.Equal(HttpStatusCode.SeeOther, run.StatusCode);
        var where = run.Headers.Location!.ToString();
        Assert.StartsWith("/tidy?run=", where);
        await k.WorkAsync();
        var done = await k.RunViewAsync(Guid.Parse(where.Split('=')[1]));
        Assert.Equal(3, done.Moved);
        Assert.Equal(1, Count(await k.GroupsAsync(), Groups.Newsletters));
        Assert.Contains("name=\"do\" value=\"undo\"", (await GetAsync(k, where)).Html);

        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(k, where, null, ("do", "undo"), ("run", done.Id.ToString("D")))).StatusCode);
        await k.WorkAsync();
        Assert.Equal(RunState.Done, (await k.RunViewAsync(done.Id)).Undo);
        Assert.Equal(3, Count(await k.GroupsAsync(), Groups.Offers));
        var runs = (await GetAsync(k, "/tidy/runs")).Html;          // taken back: the run says so and offers no second Undo
        Assert.Contains("Alles ist wieder da.", runs);
        Assert.DoesNotContain(done.Id.ToString("D"), runs);
    }

    [Fact]
    public async Task With_no_mail_named_the_server_writes_the_first_listed_one_and_leaves_it_unread()
    {
        await using var k = await WithMailsAsync();
        var (status, html) = await GetAsync(k, "/tidy/group/offers");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"keep\" value=\"m:", html);
        Assert.Contains("Diese Mail behalten", html);
        Assert.DoesNotContain("Wähle eine Mail.", html);
        Assert.Contains("<h2>Angebot eins</h2>", html);
        Assert.Contains("tri-pane s0", html);          // the step comes from the address: a phone starts at the senders
        Assert.All(k.Server.Mails, m => Assert.False(m.Seen));
        Assert.Equal(0, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_header where owner_id = $1 and seen", Ct, k.Owner));
        // a page with a question over it opens no mail
        Assert.Contains("Wähle eine Mail.", (await GetAsync(k, "/tidy/group/offers?ask=rule")).Html);
    }

    [Fact]
    public async Task The_mails_of_a_group_are_searched_narrowed_and_ordered_by_the_address()
    {
        await using var k = await WithMailsAsync();
        await k.AddAsync("Kiosk <kiosk@example.com>", "100% Angebot", "Sonder_preis", seen: true, days: 100);
        await k.LookAsync();
        async Task<string[]> Subjects(GroupMailQuery q) => [.. (await k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(q)).Value.Items.Select(m => m.Subject)];
        var all = new GroupMailQuery(Groups.Offers);
        Assert.Equal(["Angebot eins", "Angebot zwei", "Angebot drei", "100% Angebot"], await Subjects(all));
        Assert.Equal(["100% Angebot", "Angebot drei", "Angebot zwei", "Angebot eins"], await Subjects(all with { Order = GroupOrder.Oldest }));
        Assert.Equal(["100% Angebot", "Angebot drei", "Angebot eins", "Angebot zwei"], await Subjects(all with { Order = GroupOrder.Subject }));
        Assert.Equal(await Subjects(all), await Subjects(all with { Order = "at; drop table mail_header" }));
        Assert.Equal(["Angebot eins", "Angebot zwei", "Angebot drei"], await Subjects(all with { Unread = true }));
        Assert.Equal(["Angebot drei"], await Subjects(all with { Search = "  LADEN@example " }));          // the sender, any case
        Assert.Equal(["100% Angebot"], await Subjects(all with { Search = "sonder_" }));                    // the first words
        Assert.Equal(["100% Angebot"], await Subjects(all with { Search = "0% A" }));
        Assert.Empty(await Subjects(all with { Search = "%" + "x" }));
        Assert.Empty(await Subjects(all with { Search = "An_ebot" }));                                     // no wildcard of the person's
        Assert.Empty(await Subjects(all with { Search = new string('z', 5000) }));
        var second = (await k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(all with { Search = "angebot", Unread = true, Order = GroupOrder.Oldest, Limit = 2, Page = 2 })).Value;
        Assert.Equal((3L, 2, "Angebot eins"), (second.Total, second.Number, Assert.Single(second.Items).Subject));

        const string chosen = "q=Angebot&unread=1&order=oldest";
        var (status, html) = await GetAsync(k, "/tidy/group/offers?v=1&" + chosen);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("100% Angebot", html);
        Assert.Contains("name=\"q\" value=\"Angebot\"", html);
        Assert.Contains("<h2>Angebot drei</h2>", html);                                                   // the first of the order
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Matches("href=\"/tidy/group/offers\\?v=1&" + chosen + "&a=[0-9a-f-]{36}&id=", decoded);                // a row
        Assert.Contains("action=\"/tidy/group/offers?v=1&" + chosen + "\"", decoded);                            // the ticks
        var more = WebUtility.HtmlDecode((await GetAsync(k, "/tidy/mails?group=offers&" + chosen)).Html);
        Assert.DoesNotContain("100% Angebot", more);
        Assert.True(more.IndexOf("Angebot drei", StringComparison.Ordinal) < more.IndexOf("Angebot eins", StringComparison.Ordinal));

        var tick = await PostAsync(k, "/tidy/group/offers?v=1&" + chosen, null, ("keep", "s:laden@example.com"));
        Assert.Equal("/tidy/group/offers?v=1&" + chosen, tick.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Taking_a_box_away_says_no_and_the_notice_takes_it_back()
    {
        await using var k = await WithMailsAsync();
        var (_, html) = await GetAsync(k, "/tidy/group/offers");
        Assert.Contains("shop@example.com", html);
        Assert.Contains("Angebot drei", html);

        var post = await PostAsync(k, "/tidy/group/offers", null, ("keep", "s:shop@example.com"));
        Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
        Assert.Equal(1, Count(await k.GroupsAsync(), Groups.Offers));
        var cookie = Uri.UnescapeDataString(string.Join('\n', post.Headers.GetValues("Set-Cookie")));
        var undo = Regex.Match(cookie, "undo=([0-9a-f-]{36})").Groups[1].Value;
        Assert.NotEmpty(undo);
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(k, "/tidy/group/offers?undo=" + undo, null)).StatusCode);
        Assert.Equal(3, Count(await k.GroupsAsync(), Groups.Offers));

        var mail = (await k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(new GroupMailQuery(Groups.Offers))).Value.Items[0];
        await PostAsync(k, "/tidy/group/offers", null, ("keep", $"m:{mail.AccountId:D}:{mail.GmailId}"));
        Assert.Equal(2, Count(await k.GroupsAsync(), Groups.Offers));
        // turned back on in the same page: the same press with tick=1
        await PostAsync(k, "/tidy/group/offers", null, ("keep", $"m:{mail.AccountId:D}:{mail.GmailId}"), ("tick", "1"));
        Assert.Equal(3, Count(await k.GroupsAsync(), Groups.Offers));
    }

    [Fact]
    public async Task A_kept_mail_or_sender_is_proposed_again_by_its_key_and_that_is_taken_back_too()
    {
        await using var k = await WithMailsAsync();
        var mail = (await k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(new GroupMailQuery(Groups.Offers))).Value.Items[0];
        var at = $"/tidy/group/offers?a={mail.AccountId:D}&id={mail.GmailId}";
        var (one, all) = ($"m:{mail.AccountId:D}:{mail.GmailId}", "s:shop@example.com");
        Assert.Contains("value=\"" + one + "\"", (await GetAsync(k, at)).Html);

        foreach (var (value, left, words) in new[] { (one, 2, "Doch mit aufräumen"), (all, 1, "doch aufräumen") })
        {
            await PostAsync(k, "/tidy/group/offers", null, ("keep", value));
            Assert.Equal(left, Count(await k.GroupsAsync(), Groups.Offers));
            var page = (await GetAsync(k, at)).Html;
            Assert.Contains(words, page);
            Assert.Contains("value=\"b:" + value + "\"", page);
            Assert.Contains("value=\"b:" + value + "\"", (await GetAsync(k, $"/tidy/mail?group=offers&a={mail.AccountId:D}&id={mail.GmailId}")).Html);

            var again = await PostAsync(k, "/tidy/group/offers", null, ("keep", "b:" + value));
            Assert.Equal(3, Count(await k.GroupsAsync(), Groups.Offers));
            var cookie = Uri.UnescapeDataString(string.Join('\n', again.Headers.GetValues("Set-Cookie")));
            Assert.Contains("no=", cookie);          // the toast has its "Rückgängig"
            await PostAsync(k, "/tidy/group/offers?no=" + Uri.EscapeDataString(value), null);
            Assert.Equal(left, Count(await k.GroupsAsync(), Groups.Offers));
            await PostAsync(k, "/tidy/group/offers", null, ("keep", "b:" + value));
            Assert.Equal(3, Count(await k.GroupsAsync(), Groups.Offers));
        }
    }

    [Fact]
    public async Task The_target_and_from_now_on_reach_the_services()
    {
        await using var k = await WithMailsAsync();
        await PostAsync(k, "/tidy/group/offers", null, ("to", TargetKind.Archive));
        Assert.Equal(TargetKind.Archive, (await k.GroupsAsync()).Groups.Single(g => g.Group == Groups.Offers).Target.Target);
        var ask = await PostAsync(k, "/tidy/group/offers", null, ("to", TargetKind.Folder));
        Assert.Contains("ask=folder", ask.Headers.Location!.ToString());

        await PostAsync(k, "/tidy/group/offers", null, ("rule", "group"), ("target", TargetKind.Archive), ("folderof", ""));
        await PostAsync(k, "/tidy/group/offers?s=shop@example.com", null, ("rule", "sender"), ("target", TargetKind.Trash));
        var rules = (await k.CallAsync<ReadTidyRules, Base.Service.None, RulesView>(default)).Value.Rules;
        Assert.Contains(rules, r => r.Group == Groups.Offers && r.Target.Target == TargetKind.Archive);
        var own = Assert.Single(rules, r => r.Group is null);
        Assert.Equal(["shop@example.com"], own.Senders.Select(s => s.Address));

        var page = await GetAsync(k, "/tidy/rules");
        Assert.Contains("shop@example.com", page.Html);
        await PostAsync(k, "/tidy/rules", null, ("rule", own.Id.ToString("D")), ("to", TargetKind.Archive));
        await PostAsync(k, "/tidy/rules", null, ("rule", own.Id.ToString("D")), ("delete", "1"));
        Assert.Single((await k.CallAsync<ReadTidyRules, Base.Service.None, RulesView>(default)).Value.Rules);
    }

    [Fact]
    public async Task Unsubscribing_asks_first_and_names_whom_it_reaches()
    {
        await using var k = await WithMailsAsync();
        var newest = await k.AddAsync("News <news@example.com>", "Rundbrief neu", unsubscribable: true, days: 20);
        k.Server.ListHeadersOf[newest] = new Mail.Data.Mailbox.ListHeaders("<https://lists.example.com/u>", "List-Unsubscribe=One-Click");
        var (status, html) = await GetAsync(k, "/tidy/group/newsletters?s=news@example.com&ask=unsubscribe");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("lists.example.com", html);
        Assert.Contains("name=\"unsubscribe\" value=\"news@example.com\"", html);
        Assert.Empty(k.Server.Sent);

        // a mail: the dialog holds the recipient, the subject and the text in full
        var subject = "stop " + new string('s', 190);
        var text = "bye " + new string('t', 490);
        k.Server.ListHeadersOf[newest] = new Mail.Data.Mailbox.ListHeaders($"<mailto:leave@lists.example.com?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(text)}>", null);
        html = (await GetAsync(k, "/tidy/group/newsletters?s=news@example.com&ask=unsubscribe")).Html;
        foreach (var shown in new[] { "leave@lists.example.com", subject, text }) Assert.Contains(shown, html);
    }

    private static string Hidden(string html, string name) => System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value);

    /// <summary>The fields the question's form holds, as a press sends them.</summary>
    private static (string, string)[] Press(string html) => [("unsubscribe", Hidden(html, "unsubscribe")), ("way", Hidden(html, "way")), ("shown", Hidden(html, "shown"))];

    [Fact]
    public async Task A_failing_server_request_sends_no_mail_and_offers_the_mail_as_its_own_question()
    {
        await using var k = await WithMailsAsync(s => s.AddSingleton(new Mail.Integrations.UnsubscribePost(() => new Failing())));
        var newest = await k.AddAsync("News <news@example.com>", "Rundbrief neu", unsubscribable: true, days: 20);
        k.Server.ListHeadersOf[newest] = new Mail.Data.Mailbox.ListHeaders("<https://lists.example.com/u>, <mailto:leave@lists.example.com>", "List-Unsubscribe=One-Click",
            "mx.google.com; dkim=pass header.i=@example.com header.s=s1");
        var question = (await GetAsync(k, "/tidy/group/newsletters?s=news@example.com&ask=unsubscribe")).Html;
        Assert.Contains("https://lists.example.com/u", question);

        var pressed = await PostAsync(k, "/tidy/group/newsletters?s=news@example.com", null, Press(question));
        Assert.Equal(0, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_outbox where owner_id = $1", Ct, k.Owner));
        var next = (await GetAsync(k, pressed.Headers.Location!.ToString())).Html;
        Assert.Contains("leave@lists.example.com", next);
        Assert.Equal(Unsubscribed.Mail, Hidden(next, "way"));
    }

    private sealed class Failing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }

    [Fact]
    public async Task A_newer_mail_between_question_and_press_sends_nothing_and_asks_again()
    {
        await using var k = await WithMailsAsync();
        var shown = await k.AddAsync("News <news@example.com>", "Rundbrief neu", unsubscribable: true, days: 20);
        k.Server.ListHeadersOf[shown] = new Mail.Data.Mailbox.ListHeaders("<mailto:leave@lists.example.com>", null);
        const string ask = "/tidy/group/newsletters?s=news@example.com&ask=unsubscribe";
        var question = (await GetAsync(k, ask)).Html;

        var newer = await k.AddAsync("News <news@example.com>", "Rundbrief neuer", unsubscribable: true, days: 10);
        k.Server.ListHeadersOf[newer] = new Mail.Data.Mailbox.ListHeaders("<mailto:other@lists.example.net?body=other%20words>", null);
        var pressed = await PostAsync(k, "/tidy/group/newsletters?s=news@example.com", null, Press(question));

        Assert.Equal(0, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_outbox where owner_id = $1", Ct, k.Owner));
        var again = (await GetAsync(k, pressed.Headers.Location!.ToString())).Html;
        Assert.Contains("other@lists.example.net", again);
        Assert.Contains("other words", again);

        // the new question, pressed as it stands, does what it shows
        await PostAsync(k, "/tidy/group/newsletters?s=news@example.com", null, Press(again));
        Assert.Equal(1, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_outbox where owner_id = $1", Ct, k.Owner));
    }

    [Fact]
    public async Task Another_person_sees_and_changes_nothing_of_the_first()
    {
        await using var k = await WithMailsAsync();
        var run = await PostAsync(k, "/tidy", null, ("do", "run"), ("g", Groups.Offers));
        await k.WorkAsync();
        var id = run.Headers.Location!.ToString().Split('=')[1];
        var (other, session) = await k.Kit.AddPersonAsync("Ben Test", "member");
        await k.AccountAsync(other, "ben@example.com");

        foreach (var url in new[] { "/tidy", "/tidy/group/offers", "/tidy/group/newsletters", "/tidy/runs", "/tidy/rules", "/tidy?run=" + id })
        {
            var html = (await GetAsync(k, url, session)).Html;
            Assert.DoesNotContain("shop@example.com", html);
            Assert.DoesNotContain("Rundbrief", html);
            Assert.DoesNotContain(id, html.Replace("run=" + id, ""));
        }
        await PostAsync(k, "/tidy", session, ("do", "undo"), ("run", id));
        await k.WorkAsync();
        Assert.Null((await k.RunViewAsync(Guid.Parse(id))).Undo);
        await PostAsync(k, "/tidy/group/newsletters", session, ("keep", "s:news@example.com"));
        Assert.Equal(1, Count(await k.GroupsAsync(), Groups.Newsletters));
    }

    [Fact]
    public async Task The_pages_of_a_group_keep_their_budgets_and_speak_both_languages()
    {
        await using var k = await WithMailsAsync();
        var answer = await k.Kit.Client.SendAsync(k.Kit.Get("/tidy/group/offers?s=shop@example.com", k.Session), Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var counts = Counts().Match(answer.Headers.GetValues("X-Base-Counts").Single());
        var budget = Counts().Match(answer.Headers.GetValues("X-Base-Budget").Single());
        Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value), counts.Value + " / " + budget.Value);
        Assert.True(int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), counts.Value + " / " + budget.Value);

        foreach (var url in new[] { "/tidy", "/tidy/group/offers", "/tidy/rules", "/tidy/runs" })
        {
            var english = (await GetAsync(k, url, language: "en")).Html;
            Assert.DoesNotMatch(@"tidy\.[a-z]", english.Replace("tidy.css", ""));
        }
        Assert.Contains("Expired offers", (await GetAsync(k, "/tidy", language: "en")).Html);
        Assert.Contains("Abgelaufene Angebote", (await GetAsync(k, "/tidy", language: "de")).Html);
    }

    [Fact]
    public async Task The_menu_has_Aufraeumen_for_everyone_with_a_mailbox()
    {
        await using var k = await GroupKit.StartAsync();
        Mail.Inbox.BoxMenu.Set(k.Owner, [new Mail.Inbox.Box(k.Account, "Privat", "INBOX", "Inbox", "inbox", 0)]);
        Assert.Contains("href=\"/tidy\"", (await GetAsync(k, "/")).Html);
        var (_, session) = await k.Kit.AddPersonAsync("Ben Test", "member");
        Assert.DoesNotContain("href=\"/tidy\"", (await GetAsync(k, "/", session)).Html);
    }
}
