using Base.Web.Net;
using Mail.Reading;
using Mail.Tests.Compose;
using Mail.Tests.Fakes;

namespace Mail.Tests.Reading;

/// <summary>Which pictures of a mail are fetched and put in, which mails are suspicious, and how long a fetched picture is kept (DECISIONS 61). Pure: no app, no network, made-up addresses only.</summary>
public sealed class OutsidePictureRuleTests
{
    private const string Good = "mx.google.com; dkim=pass header.i=@example.com header.s=a; spf=pass smtp.mailfrom=example.com; dmarc=pass (p=REJECT) header.from=example.com";
    private const string From = "Shop <news@example.com>";

    private static Dictionary<string, OutsidePicture?> Got(string html) => MailShape.OutsideAddresses(html).ToDictionary(a => a, _ => (OutsidePicture?)FakePictures.Picture);

    private static string Put(string html) => MailShape.WithOutsidePictures(html, Got(html));

    [Fact]
    public void Img_src_the_best_of_a_srcset_background_and_url_in_styles_are_replaced()
    {
        const string Html = "<style>.a{background-image:url('https://img.example.net/css.png')} @import url(https://img.example.net/x.css); @font-face{src:url(https://img.example.net/f.woff)}</style>"
            + "<img src=\"https://img.example.net/a.png?x=1&amp;y=2\"><img src=\"https://img.example.net/small.png\" srcset=\"https://img.example.net/s.png 1x, https://img.example.net/l.png 2x\">"
            + "<img srcset=\"//img.example.net/w100.png 100w, //img.example.net/w600.png 600w\"><picture><source srcset=\"https://img.example.net/p.webp\"><img src=\"http://img.example.net/p.png\"></picture>"
            + "<table background=\"https://img.example.net/bg.png\"><tr><td style=\"background:url(&quot;https://img.example.net/td.png&quot;) no-repeat\">x</td></tr></table>"
            + "<!-- <img src=\"https://img.example.net/comment.png\"> --><a href=\"https://img.example.net/link.png\">l</a><img src=\"cid:own@example.com\">";
        Assert.Equal(["https://img.example.net/css.png", "https://img.example.net/a.png?x=1&y=2", "https://img.example.net/l.png", "//img.example.net/w600.png", "http://img.example.net/p.png",
            "https://img.example.net/bg.png", "https://img.example.net/td.png"], MailShape.OutsideAddresses(Html));
        var put = Put(Html);
        Assert.Equal(7, System.Text.RegularExpressions.Regex.Count(put, "data:image/png;base64"));
        Assert.DoesNotContain("srcset", put);
        Assert.Contains("@import url(https://img.example.net/x.css)", put);
        Assert.Contains("src:url(https://img.example.net/f.woff)", put);
        Assert.Contains("<a href=\"https://img.example.net/link.png\">", put);
        Assert.Contains("<img src=\"cid:own@example.com\">", put);
    }

    [Theory]
    [InlineData("<img src=\"https://t.example.net/o.gif\" width=\"1\" height=\"1\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" width=\"2\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" height=\"0\" width=\"600\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" style=\"width:1px;height:1px\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" style=\"display: none\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" style=\"visibility:hidden\">")]
    [InlineData("<img src=\"https://t.example.net/o.gif\" style=\"opacity:0;\">")]
    [InlineData("<IMG HIDDEN SRC=https://t.example.net/o.gif>")]
    public void A_tracking_pixel_is_never_fetched(string html)
    {
        Assert.Empty(MailShape.OutsideAddresses(html));
        Assert.False(MailShape.HasOutsidePictures(html));
    }

    [Fact]
    public void A_picture_of_normal_size_with_a_max_width_is_no_pixel()
        => Assert.Single(MailShape.OutsideAddresses("<img src=\"https://img.example.net/a.png\" width=\"600\" style=\"max-width:100%;line-height:1px;opacity:0.9\">"));

    [Fact]
    public void A_picture_that_was_not_fetched_stays_as_it_is_and_the_whole_is_limited()
    {
        const string Html = "<img src=\"https://img.example.net/a.png\">";
        Assert.Equal(Html, MailShape.WithOutsidePictures(Html, new Dictionary<string, OutsidePicture?>()));
        var big = new OutsidePicture(new byte[5 * 1024 * 1024], "image/png");
        var many = string.Concat(Enumerable.Repeat(Html, 100));
        Assert.InRange(MailShape.WithOutsidePictures(many, new Dictionary<string, OutsidePicture?> { ["https://img.example.net/a.png"] = big }).Length, 1, MailShape.MaxWithOutside);
    }

    [Fact]
    public void A_confirmed_newsletter_with_click_links_is_not_suspicious() => Assert.False(SuspiciousMail.Is(From, Good,
        "<a href=\"https://click.mailer.example.net/?u=1\">Zum Angebot</a> <a href=\"https://click.mailer.example.net/?u=2\">www.example.com</a> <a href=\"https://example.org/x\"><img src=a></a>"
        + "<a href=\"https://www.example.org/\">example.org</a> <a href=\"mailto:help@example.org\">help@example.org</a> <a href=\"https://click.mailer.example.net/f\">Preisliste.pdf</a>", spam: false, own: false));

    [Theory]
    [InlineData("<a href=\"https://evil.example.net/login\">www.bank.example.org</a>")]
    [InlineData("<a href=\"https://evil.example.net/login\">https://<b>bank</b>.example.org/konto</a>")]
    [InlineData("<a href='https://bank.example.org@evil.example.net/'>bank.example.org</a>")]
    [InlineData("<a href=\"#x\">bank.example.org</a>")]
    [InlineData("<a href=\"https://evil.example.net/\">ba\u200Bnk.example.org</a>")]
    public void A_link_whose_text_names_another_domain_is_suspicious(string html)
    {
        var other = html.Replace("bank.example.org", "bank-example.org").Replace("<b>bank</b>.example.org", "<b>bank</b>-example.org").Replace("ba\u200Bnk.example.org", "ba\u200Bnk-example.org").Replace("evil.example.net", "evil-example.net");
        Assert.True(SuspiciousMail.Is(From, Good, other, spam: false, own: false));
    }

    [Theory]
    [InlineData("\"service@bank-example.org\" <x@example.com>", true)]
    [InlineData("Bank service@bank-example.org <x@example.com>", true)]
    [InlineData("\"news@example.com\" <news@example.com>", false)]
    [InlineData("Shop <news@mail.example.com>", false)]
    public void A_name_with_an_address_of_another_domain_is_suspicious(string from, bool suspicious) => Assert.Equal(suspicious, SuspiciousMail.Is(from, Good, "", spam: false, own: false));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=example.com")]
    [InlineData("mx.google.com; dkim=fail header.i=@example.com; dmarc=fail header.from=example.com")]
    [InlineData("mx.google.com; dkim=pass header.i=@mailer-example.net; dmarc=fail header.from=example.com")]
    [InlineData("mx.google.com; dmarc=pass header.from=other-example.net")]
    [InlineData("mx.google.com (dmarc=pass); reason=\"dmarc=pass\"")]
    [InlineData("mx.other-example.net; dmarc=pass header.from=example.com")]
    public void A_sender_gmail_does_not_confirm_is_suspicious(string? header) => Assert.True(SuspiciousMail.Is(From, header, "", spam: false, own: false));

    [Theory]
    [InlineData("mx.google.com; dmarc=fail header.from=example.com", true, "sender", true)]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=example.com", true, "unconfirmed", false)]
    [InlineData(null, true, "unconfirmed", false)]
    [InlineData(null, false, null, false)]
    [InlineData("mx.google.com; dmarc=fail header.from=example.com", false, null, false)]          // at another server anyone could have written it
    public void Only_a_forged_sender_holds_pictures_back(string? header, bool gmail, string? reason, bool holds)
    {
        Assert.Equal(reason, SuspiciousMail.Reason(From, header, "", spam: false, own: false, gmail: gmail));
        Assert.Equal(holds, SuspiciousMail.HoldsPictures(reason));
    }

    [Fact]
    public void A_signature_of_the_senders_domain_confirms_without_dmarc()
    {
        Assert.False(SuspiciousMail.Is("a@news.example.com", "mx.google.com; dkim=pass header.i=@example.com header.s=a", "", spam: false, own: false));
        Assert.True(AuthenticationResults.Signed("mx.google.com; dkim=pass header.i=@mailer-example.net"));
    }

    [Fact]
    public void Spam_is_always_suspicious_and_an_own_mail_never()
    {
        Assert.True(SuspiciousMail.Is(From, Good, "", spam: true, own: false));
        Assert.False(SuspiciousMail.Is("me@example.com", null, "<a href=\"https://evil-example.net/\">bank-example.org</a>", spam: true, own: true));
    }

    [Fact]
    public void Fetched_pictures_are_kept_at_most_fifteen_minutes_apart_for_each_person_and_within_limits()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        using var store = new PictureStore(clock, personLimit: 2000, totalLimit: 3000);
        Guid anna = Guid.NewGuid(), bert = Guid.NewGuid(), account = Guid.NewGuid();
        var picture = new OutsidePicture(new byte[700], "image/png");
        store.Put(anna, account, "a", picture);
        store.Put(anna, account, "none", null);
        Assert.True(store.TryGet(anna, account, "a", out var kept) && kept == picture);
        Assert.True(store.TryGet(anna, account, "none", out kept) && kept is null);
        Assert.False(store.TryGet(bert, account, "a", out _));
        store.Put(anna, account, "b", picture);
        store.Put(anna, account, "c", picture);          // the person's oldest gives way
        Assert.False(store.TryGet(anna, account, "a", out _));
        store.Put(bert, account, "d", picture);
        store.Put(bert, account, "e", picture);          // the total
        Assert.False(store.TryGet(anna, account, "b", out _));
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.False(store.TryGet(bert, account, "e", out _));
    }
}
