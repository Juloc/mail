using Mail.Data.Mailbox;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Mail.Tests.Mailbox;

/// <summary>Which failure of a send may be tried again, which never, and which leaves open whether the mail left (DECISIONS 38).</summary>
public sealed class SendFaultTests
{
    private static SmtpCommandException Reply(int code, string text = "no", SmtpErrorCode kind = SmtpErrorCode.MessageNotAccepted) => new(kind, (SmtpStatusCode)code, text);

    [Theory]
    [InlineData(421, "4.7.0 later", SendFault.Passing, SendReason.Busy)]
    [InlineData(451, "4.3.0 later", SendFault.Passing, SendReason.Busy)]
    [InlineData(454, "4.7.0 Temporary authentication failure", SendFault.Passing, SendReason.Busy)]
    [InlineData(535, "5.7.8 refused", SendFault.Final, SendReason.SignIn)]
    [InlineData(552, "5.3.4 Your message exceeded the size limits", SendFault.Final, SendReason.TooLarge)]
    [InlineData(552, "5.7.0 This message was blocked", SendFault.Final, SendReason.Rejected)]
    [InlineData(550, "5.7.1 refused", SendFault.Final, SendReason.Rejected)]
    public void A_reply_of_the_server_is_sorted_by_its_status(int code, string text, SendFault fault, string reason)
    {
        foreach (var e in new[] { MailSendException.DuringHandOver(Reply(code, text)), MailSendException.BeforeHandOver(Reply(code, text)) })
            Assert.Equal((fault, reason), (e.Fault, e.Reason));
    }

    [Fact]
    public void A_refused_recipient_is_final_and_one_refused_for_now_is_not()
    {
        Assert.Equal(SendReason.Address, MailSendException.DuringHandOver(Reply(550, kind: SmtpErrorCode.RecipientNotAccepted)).Reason);
        Assert.Equal(SendFault.Passing, MailSendException.DuringHandOver(Reply(450, kind: SmtpErrorCode.RecipientNotAccepted)).Fault);
    }

    [Fact]
    public void A_broken_connection_is_passing_before_the_hand_over_and_not_certain_during_it()
    {
        foreach (var e in new Exception[] { new IOException(), new TimeoutException(), new System.Net.Sockets.SocketException(), new SmtpProtocolException("cut"), new MailKit.ServiceNotConnectedException() })
        {
            Assert.Equal(SendFault.Passing, MailSendException.BeforeHandOver(e).Fault);
            Assert.Equal(SendFault.Unsure, MailSendException.DuringHandOver(e).Fault);
        }
        var refused = MailSendException.BeforeHandOver(new AuthenticationException("no"));
        Assert.Equal((SendFault.Final, SendReason.SignIn), (refused.Fault, refused.Reason));
        Assert.Equal(SendFault.Passing, MailSendException.BeforeHandOver(new AuthenticationException("later", Reply(454))).Fault);
    }

    [Fact]
    public void Every_reason_has_a_text_in_both_languages()
    {
        foreach (var language in new[] { "de", "en" })
        {
            using var reader = new StreamReader(typeof(MailHost).Assembly.GetManifestResourceStream("texts/" + language + ".txt")!);
            var text = reader.ReadToEnd();
            Assert.All(SendReason.All, r => Assert.Contains($"\noutbox.reason.{r} = ", text));
        }
    }
}
