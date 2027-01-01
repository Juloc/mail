using Mail.Reading;

namespace Mail.Tests.Reading;

/// <summary>Harmless mails that are not suspicious, and the lies that stay found. Made-up mail and example addresses only.</summary>
public sealed class NewsletterTests
{
    private const string Good = "mx.google.com; dmarc=pass header.from=example.com";
    private const string From = "Shop <news@example.com>";
    private const string Click = "<a href=\"https://click.mailer.example.net/?u=1\">";

    [Theory]
    [InlineData("Jetzt ansehen.Hier klicken")]
    [InlineData("Neue Angebote.Jetzt sichern")]
    [InlineData("Mehr erfahren.Zum Shop")]
    public void A_sentence_without_a_space_is_no_domain(string words) => Assert.False(SuspiciousMail.Is(From, Good, Click + words + "</a>", spam: false, own: false));

    [Theory]
    [InlineData("paypal.com")]
    [InlineData("PayPal.Com")]
    [InlineData("PAYPAL.COM")]
    [InlineData("Paypal.De")]
    [InlineData("www.Bank.Example")]
    [InlineData("https://Bank.Example/login")]
    public void A_domain_in_the_words_over_another_address_stays_found(string words) => Assert.True(SuspiciousMail.Is(From, Good, Click + words + "</a>", spam: false, own: false));

    // a security notice as a large provider writes it: the person's own address stands in a link that leads to the provider's account page
    private const string Notice = """
        <!DOCTYPE html><html><head><meta charset="utf-8"><style>a{color:#1a73e8}</style></head><body><!--[if !mso]><!--><table width="100%"><tr><td align="center">
        <img src="https://www.example-static.com/logo.png" width="74" height="24" alt="Example"><h2>A new sign-in on Linux</h2>
        <a href="https://accounts.example.com/AccountChooser?Email=alex@example.org&amp;continue=https://myaccount.example.com/security" style="text-decoration:none">
        <table><tr><td><img src="https://lh3.example-static.com/a/photo" width="20" height="20"></td><td>alex@example.org</td></tr></table></a>
        <p>If this was you, you need not do anything.</p><a href="https://accounts.example.com/AccountChooser?continue=https://myaccount.example.com/notifications">Check activity</a>
        <p>You can also see security activity at<br><a href="https://accounts.example.com/x">https://myaccount.example.com/notifications</a></p>
        </td></tr></table><!--<![endif]--></body></html>
        """;

    private const string Account = "Example <no-reply@accounts.example.com>";
    private const string Signed = "mx.google.com; dkim=pass header.i=@accounts.example.com header.s=s1 header.b=ab/c+d; spf=pass (google.com: domain of x@bounces.example.com designates 192.0.2.7 as permitted sender) smtp.mailfrom=x@bounces.example.com; "
        + "dmarc=pass (p=REJECT sp=REJECT dis=NONE) header.from=accounts.example.com";

    [Fact]
    public void A_security_notice_that_shows_the_persons_address_is_not_suspicious() => Assert.False(SuspiciousMail.Is(Account, Signed, Notice, spam: false, own: false));

    // a security notice of a network that writes from a second domain of its own: words and target have one owner, and the footer names the address it went to
    private const string Check = """
        <table width="100%"><tr><td><p>Please check that this is your address.</p>
        <a href="https://www.example.net/help/check-email?n=1">www.example.net/help/check-email</a>
        <table><tr><td style="background:#1877f2"><a href="https://www.example.net/secure?c=2"><span>This wasn't me</span></a></td></tr></table>
        <div style="color:#aaa">This message was sent to <a href="https://www.example.net/n/?email=alex%40example.org" style="color:#aaa">alex@example.org</a>.<br>
        Example Platforms, Attention: Community Support</div></td></tr></table>
        """;

    [Fact]
    public void A_security_notice_with_the_address_in_the_footer_is_not_suspicious() => Assert.False(SuspiciousMail.Is(
        "Example <security@examplemail.com>", "mx.google.com; dkim=pass header.i=@examplemail.com; dmarc=pass header.from=examplemail.com", Check, spam: false, own: false));

    [Fact]
    public void A_notice_whose_words_name_another_owner_than_its_link_stays_found() => Assert.True(SuspiciousMail.Is(
        "Example <security@examplemail.com>", "mx.google.com; dmarc=pass header.from=examplemail.com", Check.Replace("href=\"https://www.example.net/help", "href=\"https://evil.example.org/help"), spam: false, own: false));

    [Fact]
    public void An_address_over_another_mail_address_stays_found() =>
        Assert.True(SuspiciousMail.Is(From, Good, "<a href=\"mailto:thief@example.net\">help@example.org</a>", spam: false, own: false));
}

/// <summary>The pictures of newsletters written the way common senders write them: all are seen, and the tracking pixels are not. Made-up mail and example addresses only.</summary>
public sealed class NewsletterPictureTests
{
    private static string Picture(string name) => "https://img.example.net/" + name + ".png";

    [Fact]
    public void A_long_newsletter_of_styled_cells_keeps_the_pictures_at_its_end()
    {
        // a builder writes a style on every cell and span: thousands of them before the footer
        var html = "<table>" + string.Concat(Enumerable.Repeat("<tr><td style=\"padding:0;color:#222\"><span style=\"font-size:14px\">Text</span></td></tr>", 1200))
            + "<tr><td><img src=\"" + Picture("footer") + "\" width=\"600\"></td></tr><tr><td style=\"background-image:url(" + Picture("band") + ")\">x</td></tr></table>";
        Assert.Equal([Picture("footer"), Picture("band")], MailShape.OutsideAddresses(html));
    }

    [Fact]
    public void A_mailer_newsletter_with_mobile_variants_and_spacers_shows_its_pictures_and_no_pixel()
    {
        const string Html = """
            <!--[if mso]><v:imagedata src="https://img.example.net/outlook-only.png"/><![endif]--><!--[if !mso]><!-->
            <img src="https://img.example.net/header.png" width="600" height="auto" style="display:block;max-width:100%;border:0">
            <!--<![endif]-->
            <img class="mobile" src="https://img.example.net/mobile.png" style="max-height:0;overflow:hidden;width:100%" width="100%">
            <picture><source media="(max-width:600px)" srcset="https://img.example.net/narrow.png"><img src="//img.example.net/protocol-relative.png"></picture>
            <img src="http://img.example.net/plain-http.png" width=300 height=200>
            <td background="https://img.example.net/hero.png" style="background:#fff url('https://img.example.net/hero2.png') no-repeat">
            <img src="https://t.example.net/open.gif" width="1" height="1" alt="">
            """;
        Assert.Equal([
            "https://img.example.net/header.png", "https://img.example.net/mobile.png", "//img.example.net/protocol-relative.png", "http://img.example.net/plain-http.png",
            "https://img.example.net/hero.png", "https://img.example.net/hero2.png"], MailShape.OutsideAddresses(Html));
    }
}
