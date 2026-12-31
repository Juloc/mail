using MailKit.Net.Smtp;
using MailKit.Security;

namespace Mail.Data.Mailbox;

/// <summary>What a failed send means for the mail: try again later, never again, or nobody knows whether it left.</summary>
public enum SendFault { Passing, Final, Unsure }

/// <summary>The codes of why a mail was not sent (each has a text <c>outbox.reason.</c> + code).</summary>
public static class SendReason
{
    public const string Unreachable = "unreachable", Busy = "busy", Unsure = "unsure", Address = "address", SignIn = "sign_in", TooLarge = "too_large",
        Rejected = "rejected", Broken = "broken", NoMailbox = "no_mailbox", AccessEnded = "access_ended";

    /// <summary><see cref="Unsure"/> for a mailbox at another server than Gmail, where "Sent" does not tell whether the mail left.</summary>
    public const string UnsureElsewhere = "unsure_elsewhere";

    public static readonly IReadOnlyList<string> All = [Unreachable, Busy, Unsure, UnsureElsewhere, Address, SignIn, TooLarge, Rejected, Broken, NoMailbox, AccessEnded];
}

/// <summary>
/// A send that did not succeed, sorted by what may be done now (DECISIONS 38). Where it happened matters: before the mail was handed to the server nothing left; a reply of the server with a status code says it did not take it;
/// a connection that breaks or runs out of time while the mail is handed over leaves it open (<see cref="SendFault.Unsure"/>). The message names only the reason code, never an address or a word of the server.
/// </summary>
public sealed class MailSendException(SendFault fault, string reason, Exception? inner = null) : Exception("The mail was not sent: " + reason, inner)
{
    public SendFault Fault { get; } = fault;
    public string Reason { get; } = reason;

    /// <summary>A failure while connecting or signing in: nothing was handed over.</summary>
    public static MailSendException BeforeHandOver(Exception e) => e switch
    {
        MailSendException m => m,
        SmtpCommandException c => ByStatus(c),
        // Gmail's "try again later" at sign-in is a 4xx behind the refusal
        AuthenticationException a => a.InnerException is SmtpCommandException { StatusCode: var s } && (int)s is >= 400 and < 500
            ? new(SendFault.Passing, SendReason.Busy, a)
            : new(SendFault.Final, SendReason.SignIn, a),
        _ => new(SendFault.Passing, SendReason.Unreachable, e),
    };

    /// <summary>A failure of the send itself: only a reply of the server says it did not take the mail.</summary>
    public static MailSendException DuringHandOver(Exception e) => e switch
    {
        MailSendException m => m,
        SmtpCommandException c => ByStatus(c),
        // MailKit refuses these before it sends anything (a server without international addresses, a header that cannot be written)
        NotSupportedException or FormatException or ArgumentException => new(SendFault.Final, SendReason.Broken, e),
        _ => new(SendFault.Unsure, SendReason.Unsure, e),
    };

    private static MailSendException ByStatus(SmtpCommandException c)
    {
        var code = (int)c.StatusCode;
        if (code is 530 or 534 or 535) return new(SendFault.Final, SendReason.SignIn, c);
        if (code < 500) return new(SendFault.Passing, SendReason.Busy, c);
        if (c.ErrorCode == SmtpErrorCode.RecipientNotAccepted) return new(SendFault.Final, SendReason.Address, c);
        // 5.3.4 and 5.2.3 are "too big" (RFC 3463); 552 alone is also Gmail's answer to a blocked attachment
        var large = c.Message.Contains("5.3.4", StringComparison.Ordinal) || c.Message.Contains("5.2.3", StringComparison.Ordinal) || (code == 552 && c.Message.Contains("size", StringComparison.OrdinalIgnoreCase));
        return new(SendFault.Final, large ? SendReason.TooLarge : SendReason.Rejected, c);
    }
}
