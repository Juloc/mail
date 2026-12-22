using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Coupons;
using Mail.Data.Mailbox;
using Mail.Mailboxes;
using Mail.Tests.Mailboxes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Coupons;

/// <summary>S3: the AI makes a coupon list from offer mails (decision 27). Made-up mail, shops and a made-up AI only (SEC-06). Each test fails without its rule.</summary>
public sealed partial class CouponTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_source_set_reads_nothing_and_asks_nothing()
    {
        await using var t = await CouponKit.StartAsync();
        t.Arrive("old", "Code SPRING10");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);
        t.Arrive("fresh", "Code SPRING10");
        await t.SyncCacheAsync();
        var result = await t.Round.RunAsync(Ct);

        Assert.Equal(0, t.Ai.Calls);
        Assert.Equal(0, result.Calls);
        Assert.Empty(t.Server.Searches);
        Assert.Empty(await t.RowsAsync());
    }

    [Fact]
    public async Task The_old_history_is_never_read_only_mail_after_the_switch_on()
    {
        await using var t = await CouponKit.StartAsync();
        await t.SwitchedOnThenArrive(("Neu im Laden", "Dein Code NEU10 gilt jetzt"));
        await t.Round.RunAsync(Ct);

        Assert.Equal(1, t.Ai.Calls);
        var sent = t.Ai.Texts.Single();
        Assert.Contains("Neu im Laden", sent);
        Assert.DoesNotContain("old 1", sent);
        Assert.DoesNotContain("old 2", sent);
    }

    [Fact]
    public async Task A_code_that_is_not_in_the_mail_is_dropped_and_a_valid_one_is_stored_once_even_after_two_rounds()
    {
        await using var t = await CouponKit.StartAsync();
        t.Ai.CodeOf = subject => subject == "Mit Code" ? "SPRING10" : "ERFUNDEN99";
        await t.SwitchedOnThenArrive(("Mit Code", "Nimm 10 % mit dem Code SPRING10 bis Ende März."), ("Ohne Code", "Heute 10 % auf alles, ohne Code."));

        var first = await t.Round.RunAsync(Ct);
        Assert.Equal(2, first.Asked);
        var rows = await t.RowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Code == "SPRING10");
        Assert.DoesNotContain(rows, r => r.Code == "ERFUNDEN99");             // the AI never invents a code
        Assert.Contains(rows, r => r.Code == "" && r.Value == "10 %");

        // the same mails are not asked about again ...
        await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);
        // ... and even when they are asked again, a repeat adds nothing twice
        await t.Data.Write.ExecAsync("delete from mail_coupon_seen where owner_id = $1", Ct, t.Owner);
        await t.Round.RunAsync(Ct);
        Assert.Equal(2, t.Ai.Calls);
        Assert.Equal(2, (await t.RowsAsync()).Count);
    }

    [Fact]
    public async Task The_AI_gets_only_the_shop_subject_date_and_the_text_cut_to_3000_characters()
    {
        await using var t = await CouponKit.StartAsync();
        await t.SwitchedOnThenArrive(("Angebot", new string('x', 5000) + " ENDE"));
        await t.Round.RunAsync(Ct);

        var mail = System.Text.Json.Nodes.JsonNode.Parse(t.Ai.Texts.Single())!["mails"]![0]!.AsObject();
        Assert.Equal(["n", "shop", "subject", "date", "text"], mail.Select(p => p.Key).ToArray());
        Assert.Equal("Beispiel Laden", mail["shop"]!.GetValue<string>());          // the name, not the address
        Assert.Equal(3000, mail["text"]!.GetValue<string>().Length);
        Assert.DoesNotContain("ENDE", t.Ai.Texts.Single());
        Assert.DoesNotContain("example.com", t.Ai.Texts.Single());
    }

    [Fact]
    public void The_answer_is_read_defensively_dates_lengths_and_balances()
    {
        var mails = new List<CouponMail> { new(1, "Beispiel Laden", "Angebot", new DateOnly(2026, 12, 19), "Code ABC123 und 1.250 Punkte auf deinem Konto") };
        var long60 = new string('s', 100);
        var answer = $$"""
            Hier ist es: {"1":[
              {"kind":"coupon","shop":"{{long60}}","code":"ABC123","value":"{{new string('v', 90)}}","expires":"2026-02-31"},
              {"kind":"points","shop":"Beispiel Laden","balance":"1.250 Punkte"},
              {"kind":"points","shop":"Beispiel Laden","balance":"9.999 Punkte"},
              {"kind":"nonsense","shop":"X","code":"ABC123"},
              {"kind":"coupon","shop":"Gut","value":"5 €","expires":"2027-01-15"}
            ],"7":[{"kind":"coupon","shop":"Other","code":"ABC123"}],"x":1}
            """;
        var found = CouponAnswer.Parse(answer, mails);

        Assert.Equal(3, found.Count);
        var coupon = found[0];
        Assert.Equal("ABC123", coupon.Code);
        Assert.Null(coupon.Expires);                                           // 31 February is no date
        Assert.Equal(CouponAnswer.MaxShop, coupon.Shop.Length);
        Assert.Equal(CouponAnswer.MaxValue, coupon.Value.Length);
        Assert.Equal("1.250 Punkte", Assert.Single(found, f => f.Kind == "points").Balance);      // 9.999 is not in the mail: dropped
        Assert.Equal(new DateOnly(2027, 1, 15), found[2].Expires);
        Assert.Empty(CouponAnswer.Parse("no json at all", mails));
        Assert.Empty(CouponAnswer.Parse(null, mails));
    }

    [Fact]
    public async Task The_daily_budget_stops_at_four_calls()
    {
        await using var t = await CouponKit.StartAsync();
        await t.SwitchedOnThenArrive(("Angebot 1", "Code A1"));
        for (var i = 2; i <= 4; i++)
        {
            await t.Round.RunAsync(Ct);
            t.Arrive("Angebot " + i, "Code A" + i);
            await t.SyncCacheAsync();
        }
        await t.Round.RunAsync(Ct);
        Assert.Equal(4, t.Ai.Calls);
        t.Arrive("Angebot 5", "Code A5");
        await t.SyncCacheAsync();
        var fifth = await t.Round.RunAsync(Ct);

        Assert.Equal(4, t.Ai.Calls);                // no fifth call today
        Assert.Equal(0, fifth.Calls);
        t.Clock.Now = t.Clock.Now.AddDays(1);
        await t.Round.RunAsync(Ct);
        Assert.Equal(5, t.Ai.Calls);                // the next day it goes on, and the mail that waited is asked now
        Assert.Contains("Angebot 5", t.Ai.Texts[4]);
    }

    [Fact]
    public async Task At_most_15_mails_a_round_and_the_rest_the_next_time()
    {
        await using var t = await CouponKit.StartAsync();
        await t.SwitchedOnThenArrive([.. Enumerable.Range(1, 20).Select(i => ($"Angebot {i:00}", $"Code A{i:00}"))]);
        var first = await t.Round.RunAsync(Ct);
        var second = await t.Round.RunAsync(Ct);
        Assert.Equal((15, 5), (first.Asked, second.Asked));
    }

    [Fact]
    public async Task The_tab_Werbung_is_read_with_a_recent_window_and_a_mail_in_both_counts_once()
    {
        await using var t = await CouponKit.StartAsync();
        await t.SetSourceAsync(CouponKit.Label, true);
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);                // the first sight: the label's watermark and the moment the tab was switched on
        var both = t.Arrive("In beiden", "Code BEIDE1");
        t.Server.Folders.Add(new MailFolder("[Gmail]/All Mail", "Alle", "all", 0));
        var onlyTab = t.Server.Add("[Gmail]/All Mail", "Anderer Laden <werbung@example.com>", "Nur im Tab", "Code TAB2", date: t.Clock.Now);
        var tooOld = t.Server.Add("[Gmail]/All Mail", "Alter Laden <alt@example.com>", "Vor dem Einschalten", "Code ALT3", date: t.Clock.Now.AddDays(-1));
        t.Server.Promotions.AddRange([both, onlyTab, tooOld]);
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);

        Assert.All(t.Server.Searches, q => Assert.Equal("category:promotions newer_than:2d", q));
        var subjects = t.Ai.Texts.Single();
        Assert.Contains("Nur im Tab", subjects);
        Assert.Single(Regex.Matches(subjects, "In beiden"));
        Assert.DoesNotContain("Vor dem Einschalten", subjects);
    }

    [Fact]
    public async Task Expired_coupons_are_removed_by_the_daily_step_and_the_others_stay()
    {
        await using var t = await CouponKit.StartAsync();
        var today = new DateOnly(2026, 12, 19);
        await t.AddCouponAsync("Gestern", today.AddDays(-1));
        await t.AddCouponAsync("Heute", today);
        await t.AddCouponAsync("Bald", today.AddDays(30));
        await t.AddCouponAsync("Ohne Datum", null);

        var (dropped, _) = await t.Expiry.RunAsync(Ct);
        Assert.Equal(1, dropped);
        Assert.Equal(["Bald", "Heute", "Ohne Datum"], (await t.RowsAsync()).Select(r => r.Shop).Order().ToArray());
    }

    [Fact]
    public async Task The_reminder_is_sent_once_three_days_before_and_never_for_a_coupon_without_a_date()
    {
        await using var t = await CouponKit.StartAsync();
        await t.AddCouponAsync("Beispiel Laden", new DateOnly(2026, 12, 22));
        await t.AddCouponAsync("Ohne Datum", null);
        await t.AddCouponAsync("Schon benutzt", new DateOnly(2026, 12, 22), state: "used");

        t.Clock.Now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);        // four days before
        await t.Expiry.RunAsync(Ct);
        Assert.Equal(0, await NotificationsAsync(t));

        t.Clock.Now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);        // three days before
        var (_, reminded) = await t.Expiry.RunAsync(Ct);
        Assert.Equal(1, reminded);
        Assert.Equal(1, await NotificationsAsync(t));
        var (title, link) = (await t.Data.Write.QueryAsync("select title, link from notifications where user_id = $1 and kind = 'coupon.expiring'", r => (r.GetString(0), r.GetString(1)), Ct, t.Owner)).Single();
        Assert.Equal("Gutschein läuft ab: Beispiel Laden", title);
        Assert.Equal("/coupons", link);

        await t.Expiry.RunAsync(Ct);                                                    // the same day again, and the days after: told once
        t.Clock.Now = t.Clock.Now.AddDays(1);
        await t.Expiry.RunAsync(Ct);
        Assert.Equal(1, await NotificationsAsync(t));
    }

    private static Task<long> NotificationsAsync(CouponKit t) =>
        t.Data.Write.ScalarAsync<long>("select count(*) from notifications where user_id = $1 and kind = 'coupon.expiring'", Ct, t.Owner);

    [Fact]
    public async Task Erledigt_hides_a_coupon_and_a_coupon_of_another_person_cannot_be_touched()
    {
        await using var t = await CouponKit.StartAsync();
        var (otherId, otherSession) = await t.Kit.AddPersonAsync("Ben Test", "member");
        var mine = await t.AddCouponAsync("Mein Laden", null);
        var theirs = await t.AddCouponAsync("Fremder Laden", null, owner: otherId);
        await t.AddCouponAsync("Mein Laden", null, kind: "points", code: "");

        Assert.Contains("CODE-1", await Text(t, "/coupons"));
        var refused = await t.RunAsync(t.Svc<FinishCoupon>(), theirs);                  // DATA-01: another person's id is "not found"
        Assert.Equal("coupons.not_found", refused.Error?.Code);
        Assert.Equal("open", await StateAsync(t, theirs));

        var done = await t.RunAsync(t.Svc<FinishCoupon>(), mine);
        Assert.True(done.Ok, done.Error?.Code);
        Assert.Equal("used", await StateAsync(t, mine));
        var view = await t.RunAsync(t.Svc<ReadCoupons>(), new None());
        Assert.Empty(view.Value.Open);
        Assert.Equal("coupons.not_found", (await t.RunAsync(t.Svc<FinishCoupon>(), mine)).Error?.Code);      // not open any more

        // the other person sees only their own
        var theirView = await t.RunAsync(t.Svc<ReadCoupons>(), new None(), otherSession);
        Assert.Equal("Fremder Laden", Assert.Single(theirView.Value.Open).Shop);
    }

    [Fact]
    public async Task The_page_lists_soonest_first_with_no_date_last_and_the_newest_points_per_shop()
    {
        await using var t = await CouponKit.StartAsync();
        await t.AddCouponAsync("Spaeter", new DateOnly(2027, 2, 1), code: "LATE");
        await t.AddCouponAsync("Ohne", null, code: "NODATE");
        await t.AddCouponAsync("Bald", new DateOnly(2026, 12, 21), code: "SOON");
        await t.Data.Write.ExecAsync("insert into mail_coupon (id, owner_id, account_id, gmail_id, kind, shop, balance, found) values ($1, $2, $3, 'p1', 'points', 'Beispiel Laden', '100 Punkte', now() - interval '2 days'), ($4, $2, $3, 'p2', 'points', 'Beispiel Laden', '250 Punkte', now())",
            Ct, Ids.New(), t.Owner, t.Account, Ids.New());
        await t.Data.Write.ExecAsync("update mail_account set coupon_promos = true where id = $1", Ct, t.Account);

        var html = await Text(t, "/coupons");
        Assert.True(html.IndexOf("SOON", StringComparison.Ordinal) < html.IndexOf("LATE", StringComparison.Ordinal) && html.IndexOf("LATE", StringComparison.Ordinal) < html.IndexOf("NODATE", StringComparison.Ordinal));
        Assert.Contains("250 Punkte", html);
        Assert.DoesNotContain("100 Punkte", html);
        Assert.Contains($"href=\"/mail/{t.Account:D}/g-", html);           // the shop opens the mail (the row's link), and the way back is this list
        Assert.Contains("?from=%2Fcoupons\"", html);
        Assert.Contains("Erledigt", html);               // the row's tick
    }

    private static async Task<string> Text(CouponKit t, string url) => await (await t.Kit.Client.SendAsync(t.Kit.Get(url, t.Session), Ct)).Content.ReadAsStringAsync(Ct);

    private static async Task<string> StateAsync(CouponKit t, Guid id) => (await t.Data.Write.ScalarAsync<string>("select state from mail_coupon where id = $1", Ct, id))!;

    // ---- the mailbox form ----

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    private static async Task<HttpResponseMessage> PostFormAsync(AppKit kit, string session, string url, Dictionary<string, string> fields)
    {
        var page = await kit.Client.SendAsync(kit.Get(url, session), Ct);
        var token = TokenPattern().Match(await page.Content.ReadAsStringAsync(Ct)).Groups[1].Value;
        Assert.NotEmpty(token);
        var all = new Dictionary<string, string>(fields) { ["_token"] = token, ["_confirms"] = SaveMailbox.Purpose };
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(all) };
        post.Headers.Add("Cookie", kit.Get(url, session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await kit.Client.SendAsync(post, Ct);
    }

    [Fact]
    public async Task The_mailbox_form_keeps_the_source_after_a_failed_check_and_saves_it_after_a_good_one()
    {
        var probe = new FakeProbe();
        await using var kit = await AppKit.StartAsync(services: s => s.AddSingleton<IMailboxProbe>(probe));
        var (owner, session) = await kit.AddPersonAsync("anna-coupons", "member");
        var account = await kit.AddAccountAsync(owner, "anna@example.com", "Privat");
        var data = kit.App.Services.GetRequiredService<DataSources>();
        await data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'Angebote', 'Angebote', 'label')", Ct, owner, account.Id);
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var url = $"/settings/mailboxes/{account.Id}";
        Dictionary<string, string> Form(string act, string folder, bool promos)
        {
            var f = new Dictionary<string, string> { ["name"] = "Privat", ["address"] = "anna@example.com", ["password"] = "", ["act"] = act, ["cleanup"] = "off", ["coupon_folder"] = folder };
            if (promos) f["coupon_promos"] = "1";
            return f;
        }

        // the dialog offers the account's labels, and nothing is on by default
        var html = await (await kit.Client.SendAsync(kit.Get(url, session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"Angebote\"", html);
        Assert.False((await store.GetAsync(owner, account.Id, Ct))!.CouponPromos);

        // a failed check shows the form again with the chosen label and the switch kept, and saves nothing
        probe.Refuse = "mailbox.auth_failed";
        var failed = await PostFormAsync(kit, session, url, Form("check", "Angebote", true));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        var again = await failed.Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"Angebote\" selected", again);
        Assert.Matches("name=\"coupon_promos\"[^>]*checked", again);
        var unchanged = (await store.GetAsync(owner, account.Id, Ct))!;
        Assert.Equal(("", false), (unchanged.CouponFolder, unchanged.CouponPromos));

        // a good save stores both
        probe.Refuse = null;
        Assert.Equal(HttpStatusCode.SeeOther, (await PostFormAsync(kit, session, url, Form("save", "Angebote", true))).StatusCode);
        var saved = (await store.GetAsync(owner, account.Id, Ct))!;
        Assert.Equal(("Angebote", true), (saved.CouponFolder, saved.CouponPromos));

        // a folder that is no label of the account is refused and changes nothing
        var bad = await PostFormAsync(kit, session, url, Form("save", "Fremd", false));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal("Angebote", (await store.GetAsync(owner, account.Id, Ct))!.CouponFolder);
    }
}
