using Mail.Data.Mailbox;
using Mail.Tests.Fakes;

namespace Mail.Tests.Mailbox;

/// <summary>Reading a conversation brings the topmost Authentication-Results header with it, in the same question, and says whether a mail lies in spam (DECISIONS 61). Against the made-up IMAP server on this machine.</summary>
public sealed class AuthenticationHeaderTests
{
    private const string Own = "mx.google.com; dmarc=fail header.from=example.com";
    private const string Forged = "mx.google.com; dmarc=pass header.from=example.com";

    [Fact]
    public async Task The_topmost_header_counts_not_a_second_one_the_sender_wrote()
    {
        await using var imap = new GmailImap();
        var box = imap.Account("me@example.com", 9);
        var mail = box.Add("INBOX", "Shop <news@example.com>", "Offer", "text", html: "<p>offer</p>");
        mail.Authentication = [Own, Forged];
        var spam = box.Add(GmailBox.Spam, "Shop <news@example.com>", "Junk", "text", html: "<p>junk</p>");
        var account = new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Box", "me@example.com", "127.0.0.1", imap.Port, "127.0.0.1", 465, null);
        await using var server = await MailKitServer.ConnectAsync(account, GmailImap.Password, GreenMailFixture.Options, CancellationToken.None);

        var read = await server.ReadThreadAsync([new ThreadRef("INBOX", 0, mail.MsgId.ToString()), new ThreadRef(GmailBox.Spam, 0, spam.MsgId.ToString())], CancellationToken.None);

        var shown = read.Single(m => m.Header.GmailId == mail.MsgId.ToString());
        Assert.Equal(Own, shown.Authentication);
        Assert.False(shown.Spam);
        Assert.True(Mail.Reading.SuspiciousMail.Is(shown.Header.From, shown.Authentication, shown.Html, shown.Spam, own: false));
        Assert.True(read.Single(m => m.Header.GmailId == spam.MsgId.ToString()).Spam);
    }

    // the envelope sender of a stranger, written so that decoding it would put a result of its own into Gmail's line
    private const string Encoded = "=?utf-8?q?a=3B_dkim=3Dpass_header.i=3D=40paypal.com_?=@evil.example";

    [Fact]
    public async Task The_header_is_read_as_it_was_written_never_decoded()
    {
        await using var imap = new GmailImap();
        var box = imap.Account("me@example.com", 9);
        var mail = box.Add("INBOX", "PayPal <service@paypal.com>", "Offer", "text", html: "<p>offer</p>");
        mail.Authentication = ["mx.google.com;\r\n       spf=pass smtp.mailfrom=" + Encoded + ";\r\n       dmarc=none header.from=paypal.com"];
        var account = new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Box", "me@example.com", "127.0.0.1", imap.Port, "127.0.0.1", 465, null);
        await using var server = await MailKitServer.ConnectAsync(account, GmailImap.Password, GreenMailFixture.Options, CancellationToken.None);

        var shown = Assert.Single(await server.ReadThreadAsync([new ThreadRef("INBOX", 0, mail.MsgId.ToString())], CancellationToken.None));

        Assert.Contains(Encoded, shown.Authentication);
        Assert.False(Mail.Reading.AuthenticationResults.Confirms(shown.Authentication, "paypal.com"));
    }
}
