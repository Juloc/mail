using System.Diagnostics;
using System.Net;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;

namespace Mail.Tests.Reading;

/// <summary>What a mail made to hurt must not be able to do (security review of the pictures, DECISIONS 61): cost minutes, fill the heap, pass as confirmed or take the readable mail away.</summary>
[Collection(nameof(Alone))]
public sealed class PictureReviewTests
{
    private const string From = "Shop <news@evil.example.net>";
    private const string Good = "mx.google.com; dkim=pass header.i=@evil.example.net; dmarc=pass header.from=evil.example.net";

    private static string Repeat(string text, int times) => string.Concat(Enumerable.Repeat(text, times));

    [Fact]
    public void A_huge_row_of_urls_in_a_style_costs_no_time()
    {
        var watch = Stopwatch.StartNew();
        MailShape.OutsideAddresses("<table><style>" + Repeat("url(//a.example.net/c)", 200_000));          // 4.4 MB
        MailShape.OutsideAddresses("<table><style>;" + new string(' ', 500_000) + Repeat("url(x)", 80_000));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public void At_most_two_thousand_urls_and_elements_are_looked_at()
    {
        var html = "<style>" + string.Concat(Enumerable.Range(0, 3000).Select(i => "a{background:url(//a.example.net/" + i + ")}")) + "</style>";
        Assert.Equal(2000, MailShape.OutsideAddresses(html).Count);
    }

    [Fact]
    public void One_picture_is_put_in_at_most_twice()
    {
        var html = Repeat("<img src=\"https://a.example.net/p.png\">", 4);
        var put = MailShape.WithOutsidePictures(html, new Dictionary<string, OutsidePicture?> { ["https://a.example.net/p.png"] = FakePictures.Picture });
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(put, "data:image/png"));
    }

    [Theory]
    [InlineData("<a title=\"href=https://paypal.example.com/\" href=\"https://evil.example.net/\">www.paypal.example.com</a>")]
    [InlineData("<!--><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<!---><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<!-- x --!><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<a href=\"https://evil.example.net/\">www.paypal.example&period;com</a>")]
    [InlineData("<a href=\"https://evil.example.net/\">www.paypal.example&#46com</a>")]
    [InlineData("<a href=https://evil.example.net/ x<>www.paypal.example.com</a>")]
    [InlineData("<a href=\"https://evil.example.net/\">www.pay<x<>pal.example.com</a>")]
    public void A_link_that_hides_its_lie_is_still_suspicious(string html) => Assert.True(SuspiciousMail.Is(From, Good, html, spam: false, own: false));

    [Theory]
    [InlineData("<a href=\"https://evil.example.net/\"><style></a></style>www.paypal.example.com</a>")]
    [InlineData("<title><!--</title><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<textarea><a title=\"</textarea><a href=\"https://evil.example.net/\">www.paypal.example.com</a>")]
    [InlineData("<a ='x' href=\"https://paypal.example.com/\" href=\"https://evil.example.net/\">www.paypal.example.com</a>")]
    [InlineData("<a href=\"https://evil.example.net/\"><script></a></script>www.paypal.example.com</a>")]
    [InlineData("<a href=\"https://evil.example.net/\"><iframe></a></iframe>www.paypal.example.com</a>")]
    [InlineData("<xmp><!--</xmp><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<noembed><!--</noembed><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<noframes><!--</noframes><a href=\"https://evil.example.net/\">www.paypal.example.com</a><!-- -->")]
    [InlineData("<svg><style></svg><a href=\"https://evil.example/\">www.paypal.com</a>")]
    [InlineData("<svg><style><p><a href=\"https://evil.example/\">www.paypal.com</a>")]
    [InlineData("<math><title><p><a href=\"https://evil.example/\">www.paypal.com</a>")]
    public void What_a_browser_takes_as_text_hides_no_link(string html) => Assert.True(SuspiciousMail.Is(From, Good, html, spam: false, own: false));

    [Theory]
    [InlineData("<svg/><style>p{}</style><p>x</p>")]
    [InlineData("<style>p{}</style><svg width=\"1\"></svg>")]
    public void A_drawing_that_hides_nothing_is_not_suspicious(string html) => Assert.False(SuspiciousMail.Is(From, Good, html, spam: false, own: false));

    [Fact]
    public void Nothing_inside_a_text_element_is_a_picture()
    {
        const string Html = "<textarea><img src=\"https://a.example.net/1\"></textarea><title><!--</title><img src=\"https://a.example.net/2\"><script><!--</script><img src=\"https://a.example.net/3\">";
        Assert.Equal(["https://a.example.net/2", "https://a.example.net/3"], MailShape.OutsideAddresses(Html));
    }

    [Theory]
    [InlineData("news.shop.co.uk", "www.shop.co.uk", true)]
    [InlineData("a.github.io", "b.github.io", false)]
    [InlineData("evil.me.uk", "victim.me.uk", false)]
    public void An_owner_is_the_label_before_the_shared_suffix(string one, string other, bool same) => Assert.Equal(same, Domains.Same(one, other));

    [Fact]
    public async Task Making_the_pictures_holds_its_place_no_longer_than_it_takes()
    {
        using var builds = new PictureBuilds();
        using var store = new PictureStore(TimeProvider.System);
        for (var i = 0; i < 3; i++)
            await MailPictures.IntoAsync("<img src=\"https://a.example.net/p.png\">", Guid.NewGuid(), Guid.NewGuid(), new FakePictures(), store, builds, CancellationToken.None);
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var one = await builds.EnterAsync(soon.Token);
        using var two = await builds.EnterAsync(soon.Token);
        Assert.True(one is not null && two is not null);
    }

    [Theory]
    [InlineData("<table><tr><td>no picture from outside</td></tr></table>")]
    [InlineData("<table><tr><td>one that gives nothing<img src=\"https://img.example.net/gone.png\"></td></tr></table>")]
    public async Task A_frame_with_no_picture_to_put_in_answers_with_the_mail(string html)
    {
        await using var kit = await ReadingKit.StartAsync();
        kit.Pictures.Refused.Add("https://img.example.net/gone.png");
        var a = await kit.PersonAsync("Anna None");
        var mail = a.Server.InThread("r", "INBOX", "Ben <ben@example.com>", "Offer", "x");
        a.Server.Body(mail, null, html);
        await kit.SyncAsync(a);

        var answer = await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/html?pictures=1").WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("<table>", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public void A_link_with_more_words_than_are_read_is_suspicious() => Assert.True(SuspiciousMail.Is(From, Good,
        "<a href=\"https://evil.example.net/\"><span style=display:none>" + new string('x', 4100) + "</span>www.paypal.example.com</a>", spam: false, own: false));

    [Fact]
    public void A_hundred_mails_of_unclosed_tags_are_judged_in_two_seconds()
    {
        var html = "<table>" + Repeat("<a ", 10_000);          // 30 kB
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 100 && watch.Elapsed < TimeSpan.FromSeconds(5); i++)
        {
            MailShape.HasOutsidePictures(html);
            SuspiciousMail.Is(From, Good, html, spam: false, own: false);
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    [Fact]
    public void A_failed_check_of_the_senders_domain_wins_over_a_signature()
        => Assert.False(AuthenticationResults.Confirms("mx.google.com; dkim=pass header.i=@example.com; dmarc=fail header.from=example.com", "example.com"));

    [Theory]
    [InlineData("evil.me.uk", "victim.me.uk")]
    [InlineData("evil.onmicrosoft.com", "victim.onmicrosoft.com")]
    [InlineData("evil.github.io", "victim.github.io")]
    [InlineData("evil.web.app", "victim.web.app")]
    [InlineData("evil.pages.dev", "victim.pages.dev")]
    [InlineData("evil.herokuapp.com", "victim.herokuapp.com")]
    [InlineData("evil.azurewebsites.net", "victim.azurewebsites.net")]
    [InlineData("evil.cloudfront.net", "victim.cloudfront.net")]
    [InlineData("evil.s3.amazonaws.com", "victim.s3.amazonaws.com")]
    [InlineData("evil.blogspot.com", "victim.blogspot.com")]
    public void Two_names_under_a_shared_suffix_are_two_owners(string one, string other) => Assert.False(Domains.Same(one, other));

    [Fact]
    public async Task A_frame_whose_pictures_fail_still_shows_the_mail()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Fail");
        var mail = a.Server.InThread("r", "INBOX", "Ben <ben@example.com>", "Offer", "x");
        a.Server.Body(mail, null, "<table><tr><td>readable offer<img src=\"https://img.example.net/a.png\"></td></tr></table>");
        await kit.SyncAsync(a);
        kit.Pictures.Fails = true;

        var answer = await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/html?pictures=1");

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("readable offer", await answer.Content.ReadAsStringAsync());
    }
}
