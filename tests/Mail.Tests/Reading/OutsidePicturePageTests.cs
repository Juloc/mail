using System.Net;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Reading;
using Base.Data;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Reading;

/// <summary>The reading page and the frame's HTML with pictures from outside (DECISIONS 61). The fetcher is a fake: nothing is asked of any server.</summary>
public sealed class OutsidePicturePageTests
{
    private const string Ben = "Ben Muster <ben@example.com>";
    private const string Good = "mx.google.com; dmarc=pass header.from=example.com";
    private const string Forged = "mx.google.com; dmarc=fail header.from=example.com";
    private const string Html = "<table><tr><td>Offer<img src=\"https://img.example.net/a.png\"><img src=\"https://t.example.net/o.gif\" width=1></td></tr></table>";

    [Fact]
    public async Task A_confirmed_mail_gets_a_second_frame_and_only_pictures_1_fetches()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pictures");
        var mail = a.Server.InThread("r", "INBOX", Ben, "Offer", "x");
        a.Server.Body(mail, null, Html);
        a.Server.Authentication[mail.GmailId] = Good;
        await kit.SyncAsync(a);
        var at = ReadingKit.Address(a, mail.GmailId);
        var frame = $"/mail/{a.Account:D}/{mail.GmailId}/html";

        var page = await kit.PageAsync(a, at);
        Assert.Contains($"data-first=\"{frame}\"", page);
        Assert.Contains($"data-then=\"{frame}?pictures=1\"", page);
        Assert.DoesNotContain("Bilder anzeigen", page);

        var plain = await (await kit.GetAsync(a, frame)).Content.ReadAsStringAsync();
        Assert.Contains("https://img.example.net/a.png", plain);
        Assert.Empty(kit.Pictures.Asked);                          // without pictures=1 nothing is fetched

        var with = await (await kit.GetAsync(a, frame + "?pictures=1")).Content.ReadAsStringAsync();
        Assert.Contains(FakePictures.Data, with);
        Assert.Contains("https://t.example.net/o.gif", with);       // the pixel stays a blocked address
        Assert.Equal(["https://img.example.net/a.png"], kit.Pictures.Asked);

        await kit.GetAsync(a, frame + "?pictures=1");
        Assert.Single(kit.Pictures.Asked);                          // kept a short while: nothing is asked again
    }

    [Fact]
    public async Task A_forged_sender_shows_a_sentence_and_fetches_only_after_bilder_anzeigen()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Doubt");
        var first = a.Server.InThread("th", "INBOX", Ben, "Offers", "x");
        var second = a.Server.InThread("th", "INBOX", Ben, "Offers", "x");
        foreach (var m in new[] { first, second })
        {
            a.Server.Body(m, null, Html);
            a.Server.Authentication[m.GmailId] = Forged;
        }
        await kit.SyncAsync(a);
        var at = ReadingKit.Address(a, second.GmailId);
        string Frame(Mail.Data.Mailbox.MailHeader m) => $"/mail/{a.Account:D}/{m.GmailId}/html";

        var held = await kit.PageAsync(a, at);
        Assert.Contains("Diese Mail wirkt verdächtig, darum fehlen ihre Bilder.", held);
        Assert.Contains($"href=\"{at}?images={first.GmailId}\"", held);
        Assert.DoesNotContain("pictures=1", held);
        Assert.Empty(kit.Pictures.Asked);

        var one = await kit.PageAsync(a, at + "?images=" + first.GmailId);
        Assert.Contains($"data-then=\"{Frame(first)}?pictures=1\"", one);
        Assert.Contains($"src=\"{Frame(second)}\"", one);
        Assert.DoesNotContain(Frame(second) + "?pictures=1", one);
        Assert.Contains(FakePictures.Data, await (await kit.GetAsync(a, Frame(first) + "?pictures=1")).Content.ReadAsStringAsync());
    }

    private const string Warning = "Diese Mail wirkt verdächtig. Schau dir den Absender an, bevor du etwas anklickst.";

    [Theory]
    [InlineData(null)]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=example.com")]
    [InlineData("mx.google.com; dkim=pass header.i=@mailer-example.net")]
    public async Task A_mail_that_only_looks_suspicious_loads_its_pictures_and_carries_a_warning(string? authentication)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Warn");
        var mail = a.Server.InThread("r", "INBOX", Ben, "Offer", "x");
        a.Server.Body(mail, null, Html);
        if (authentication is not null) a.Server.Authentication[mail.GmailId] = authentication;
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("?pictures=1", page);
        Assert.Contains(Warning, page);
        Assert.DoesNotContain("Bilder anzeigen", page);
    }

    // a shop's own short address in a link's words ("shop.example.org" over a click counter), as the big senders write them
    private const string OtherWords = "<p>Dein Anmeldecode lautet 482913.</p><p><a href=\"https://click.example.net/x\">shop.example.org</a></p><img src=\"https://img.example.net/a.png\" width=\"600\">";
    private const string Confirmed = "mx.google.com; dkim=pass header.i=@example.com header.s=a; dmarc=pass (p=REJECT) header.from=example.com";

    [Theory]
    [InlineData("News <news@example.com>", "Service <service@example.com>", 60, "INBOX", false)]        // the same domain for a while
    [InlineData("News <news@example.com>", "Service <service@example.com>", 5, "INBOX", true)]          // only since last week
    [InlineData("News <news@example.com>", "Other <news@example.net>", 60, "INBOX", true)]              // somebody else
    [InlineData("News <news@example.com>", "News <news@example.com>", 60, "Junk", true)]                // known from spam is not known
    public async Task A_link_with_other_words_is_no_reason_to_warn_when_the_confirmed_sender_has_written_for_a_while(string from, string earlier, int days, string folder, bool warns)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Known");
        a.Server.Folders.Add(new("Junk", "Junk", "junk", 0));
        var old = a.Server.InThread("old", folder, earlier, "Hello", "x", date: DateTimeOffset.UtcNow.AddDays(-days));
        var mail = a.Server.InThread("r", "INBOX", from, "Anmeldung", "x", date: DateTimeOffset.UtcNow);
        a.Server.Body(mail, null, OtherWords);
        a.Server.Authentication[mail.GmailId] = Confirmed;
        await kit.SyncAsync(a);
        await kit.Kit.App.Services.GetRequiredService<NpgsqlDataSource>().ExecAsync("update mail_header set arrived = now() - make_interval(days => $2) where gmail_id = $1", default, old.GmailId, days);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("?pictures=1", page);
        Assert.Equal(warns, page.Contains(Warning, StringComparison.Ordinal));
        Assert.Equal(!warns, page.Contains("482913", StringComparison.Ordinal) && page.Contains("Code kopieren", StringComparison.Ordinal));          // a known sender's code has its key, a stranger's with such a link has none
    }

    [Fact]
    public async Task An_address_anybody_can_get_is_known_only_as_a_whole()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Anybody");
        var old = a.Server.InThread("old", "INBOX", "Friend <made-up-friend-0001@gmx.de>", "Hello", "x");
        await kit.SyncAsync(a);
        var db = kit.Kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        await db.ExecAsync("update mail_header set arrived = now() - interval '90 days' where gmail_id = $1", default, old.GmailId);
        var owner = (await db.QueryAsync("select owner_id from mail_account where id = $1", static r => r.GetGuid(0), default, a.Account)).Single();

        Assert.Equal(["made-up-friend-0001@gmx.de"], await KnownSenders.OfAsync(db, owner, ["made-up-friend-0001@gmx.de", "made-up-stranger-0002@gmx.de"], [], default));
        Assert.Empty(await KnownSenders.OfAsync(db, Guid.NewGuid(), ["made-up-friend-0001@gmx.de"], [], default));
    }

    [Theory]
    [InlineData("Junk", false)]
    [InlineData("INBOX", true)]
    public async Task At_another_server_only_the_junk_folder_holds_pictures_back_and_nobody_is_warned_for_being_unconfirmed(string folder, bool loads)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Elsewhere");
        a.Server.Folders.Add(new("Junk", "Junk", "junk", 0));
        var mail = a.Server.InThread("r", folder, Ben, "Offer", "x");
        a.Server.Body(mail, null, Html);
        await kit.SyncAsync(a);
        await kit.Kit.App.Services.GetRequiredService<NpgsqlDataSource>().ExecAsync("update mail_account set kind = 'other' where id = $1", default, a.Account);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Equal(loads, page.Contains("?pictures=1", StringComparison.Ordinal));
        Assert.Equal(!loads, page.Contains("Diese Mail wirkt verdächtig, darum fehlen ihre Bilder.", StringComparison.Ordinal));
        Assert.DoesNotContain(Warning, page);
    }

    [Fact]
    public async Task Held_back_pictures_leave_one_log_line_with_a_fixed_word()
    {
        var logs = new LogLines();
        await using var kit = await ReadingKit.StartAsync(logs: logs);
        var a = await kit.PersonAsync("Anna Log");
        var mail = a.Server.InThread("r", "INBOX", Ben, "Secret subject", "x");
        a.Server.Body(mail, null, Html);
        a.Server.Authentication[mail.GmailId] = Forged;
        await kit.SyncAsync(a);
        await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));

        var line = Assert.Single(logs.All, l => l.Text.StartsWith("Pictures of a mail", StringComparison.Ordinal));
        Assert.Equal((Microsoft.Extensions.Logging.LogLevel.Information, "Pictures of a mail are held back: sender."), line);
    }

    [Fact]
    public async Task An_own_sent_mail_is_never_suspicious()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Sent");
        var mail = a.Server.InThread("r", "[Gmail]/Sent Mail", "me@example.com", "Own", "x");
        a.Server.Body(mail, null, Html);
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("?pictures=1", page);
        Assert.DoesNotContain("Bilder anzeigen", page);
    }

    [Fact]
    public async Task Another_persons_mail_is_not_found_with_pictures_1_and_nothing_is_fetched()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Own");
        var b = await kit.PersonAsync("Bert Other", address: "bert@example.com");
        var mail = a.Server.InThread("r", "INBOX", Ben, "Private", "x");
        a.Server.Body(mail, null, Html);
        await kit.SyncAsync(a);
        await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));

        foreach (var account in new[] { a.Account, b.Account })
            Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(b, $"/mail/{account:D}/{mail.GmailId}/html?pictures=1")).StatusCode);
        Assert.Empty(kit.Pictures.Asked);
    }
}
