using System.Diagnostics;
using System.Net;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;

namespace Mail.Tests.Reading;

/// <summary>What a mail made to hurt must not be able to do (security review of the pictures, DECISIONS 61): cost minutes, fill the heap, pass as confirmed or take the readable mail away.</summary>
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
