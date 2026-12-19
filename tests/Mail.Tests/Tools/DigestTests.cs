using Base.Data;
using System.Text.Json.Nodes;
using Mail.Tools;
using static Mail.Tests.ToolHarness;

namespace Mail.Tests;

/// <summary>S5: mail_digest answers from Mail's own copy: counted since the time asked, only the person's own rows (DATA-01), no mailbox opened, at most 7 days back, coupons without their code.</summary>
public class DigestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task SeedInboxAsync(ToolHarness h, Person p, int unread = 0)
    {
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread, synced_at) values ($1, $2, 'INBOX', 'INBOX', 'inbox', $3, now())", Ct, p.Id, p.Account, unread);
    }

    private static Task MailAsync(ToolHarness h, Person p, int uid, TimeSpan age, string subject = "Hello", string snippet = "A snippet.", string folder = "INBOX") =>
        h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet) values ($1, $2, $6, $3, $4, 't', 'Anna <anna@example.com>', $4, $5, $7)",
            Ct, p.Id, p.Account, (long)uid, subject, DateTimeOffset.UtcNow - age, folder, snippet);

    private static Task CouponAsync(ToolHarness h, Person p, string shop, int? inDays, string code = "", string state = "open", string kind = "coupon") =>
        h.Data.Write.ExecAsync("insert into mail_coupon (id, owner_id, account_id, gmail_id, kind, shop, code, value, expires, state) values ($1, $2, $3, $4, $5, $6, $7, '5 EUR', $8, $9)",
            Ct, Guid.NewGuid(), p.Id, p.Account, "g-" + Guid.NewGuid().ToString("N"), kind, shop, code, inDays is null ? null : DateOnly.FromDateTime(DateTime.UtcNow.AddDays(inDays.Value)), state);

    [Fact]
    public async Task Only_mails_since_the_time_are_counted_and_listed_newest_first_at_most_15()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await SeedInboxAsync(h, mia, unread: 3);
        for (var i = 1; i <= 20; i++) await MailAsync(h, mia, i, TimeSpan.FromMinutes(i * 10), subject: "New " + i);   // 10 minutes to 200 minutes old
        await MailAsync(h, mia, 99, TimeSpan.FromHours(30), subject: "Too old");
        await MailAsync(h, mia, 100, TimeSpan.FromMinutes(5), subject: "In another folder", folder: "Familie");
        await h.SeedFoldersAsync(mia.Id, mia.Account, "Familie");

        var (isError, body) = await h.CallAsync(mia, "digest");
        Assert.False(isError);
        var box = P(body, "mailboxes")![0]!;
        Assert.Equal(20, P(box, "newCount")!.GetValue<int>());
        Assert.Equal(3, P(box, "unread")!.GetValue<int>());
        var newest = P(box, "newest")!.AsArray();
        Assert.Equal(15, newest.Count);
        Assert.Equal(["New 1", "New 2", "New 3"], newest.Take(3).Select(m => P(m, "subject")!.GetValue<string>()));
        Assert.DoesNotContain(newest, m => P(m, "subject")!.GetValue<string>() is "Too old" or "In another folder");
        Assert.Equal("mia@example.com", P(box, "account")!.GetValue<string>());

        var (_, later) = await h.CallAsync(mia, "digest", new { since = (DateTimeOffset.UtcNow - TimeSpan.FromMinutes(45)).ToString("O") });
        Assert.Equal(4, P(P(later, "mailboxes")![0], "newCount")!.GetValue<int>());
    }

    [Fact]
    public async Task Another_persons_mails_tidy_rows_and_coupons_never_appear()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var max = await h.AddAsync("Max");
        foreach (var p in new[] { mia, max }) { await SeedInboxAsync(h, p, 1); await MailAsync(h, p, 1, TimeSpan.FromMinutes(5), subject: "Secret of " + p.Id); await CouponAsync(h, p, "Shop of " + p.Id, 2); }
        await h.Data.Write.ExecAsync("insert into mail_tidy (id, owner_id, account_id, uid, state) values ($1, $2, $3, 1, 'proposed'), ($4, $5, $6, 2, 'proposed'), ($7, $5, $6, 3, 'moved')",
            Ct, Guid.NewGuid(), max.Id, max.Account, Guid.NewGuid(), mia.Id, mia.Account, Guid.NewGuid());

        var (_, body) = await h.CallAsync(mia, "digest");
        var boxes = P(body, "mailboxes")!.AsArray();
        Assert.Single(boxes);
        Assert.Equal(1, P(boxes[0], "newCount")!.GetValue<int>());
        Assert.Equal(1, P(boxes[0], "tidyOpen")!.GetValue<int>());           // only Mia's proposed one; her "moved" row does not count
        var text = body.ToJsonString();
        Assert.DoesNotContain(max.Id.ToString(), text);
        Assert.Contains(mia.Id.ToString(), text);
        Assert.Single(P(body, "couponsSoon")!.AsArray());
    }

    [Fact]
    public async Task The_digest_never_opens_a_mail_server_connection()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await SeedInboxAsync(h, mia);
        await MailAsync(h, mia, 1, TimeSpan.FromMinutes(5));
        h.Factory.Hang = true;                                              // a Gmail that never answers would show at once

        var (isError, _) = await h.CallAsync(mia, "digest");
        Assert.False(isError);
        Assert.Equal(0, h.Factory.Opens);
        Assert.Empty(h.Factory.Calls);
    }

    [Fact]
    public async Task A_since_older_than_seven_days_is_cut_to_seven_days_and_a_bad_one_is_a_field_error()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await SeedInboxAsync(h, mia);
        await MailAsync(h, mia, 1, TimeSpan.FromDays(6), subject: "Six days");
        await MailAsync(h, mia, 2, TimeSpan.FromDays(9), subject: "Nine days");

        var (isError, body) = await h.CallAsync(mia, "digest", new { since = DateTimeOffset.UtcNow.AddDays(-30).ToString("O") });
        Assert.False(isError);
        var box = P(body, "mailboxes")![0]!;
        Assert.Equal(1, P(box, "newCount")!.GetValue<int>());
        Assert.Equal("Six days", P(P(box, "newest")![0], "subject")!.GetValue<string>());
        Assert.True(DateTimeOffset.Parse(P(body, "since")!.GetValue<string>()) > DateTimeOffset.UtcNow.AddDays(-7.1));

        var (bad, why) = await h.CallAsync(mia, "digest", new { since = "yesterday-ish" });
        Assert.True(bad);
        Assert.Contains("since", why.ToJsonString());
    }

    [Fact]
    public async Task Coupons_are_only_those_open_and_expiring_within_seven_days_and_never_show_the_code()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await SeedInboxAsync(h, mia);
        await CouponAsync(h, mia, "Soon", 3, code: "SECRET-CODE-7");
        await CouponAsync(h, mia, "Soon without code", 1);
        await CouponAsync(h, mia, "Far", 20, code: "FAR-CODE");
        await CouponAsync(h, mia, "Never", null, code: "NEVER-CODE");
        await CouponAsync(h, mia, "Used", 2, code: "USED-CODE", state: "used");
        await CouponAsync(h, mia, "Points", 2, code: "POINTS-CODE", kind: "points");
        await CouponAsync(h, mia, "Gone", -2, code: "GONE-CODE");

        var (_, body) = await h.CallAsync(mia, "digest");
        var soon = P(body, "couponsSoon")!.AsArray();
        Assert.Equal(["Soon without code", "Soon"], soon.Select(x => P(x, "shop")!.GetValue<string>()));
        Assert.False(P(soon[0], "hasCode")!.GetValue<bool>());
        Assert.True(P(soon[1], "hasCode")!.GetValue<bool>());
        Assert.DoesNotContain("CODE", body.ToJsonString());
    }
}
