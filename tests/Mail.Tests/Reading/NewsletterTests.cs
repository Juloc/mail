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

    [Fact]
    public void An_address_over_another_mail_address_stays_found() =>
        Assert.True(SuspiciousMail.Is(From, Good, "<a href=\"mailto:thief@example.net\">help@example.org</a>", spam: false, own: false));
}
