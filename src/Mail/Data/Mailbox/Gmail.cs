using Base.Core;

namespace Mail.Data.Mailbox;

/// <summary>Mail connects to Gmail only (DECISIONS: Gmail only, fixed servers): the servers are these and a person never types a host or a port.</summary>
public static class Gmail
{
    public const string ImapHost = "imap.gmail.com";
    public const int ImapPort = 993;
    public const string SmtpHost = "smtp.gmail.com";
    public const int SmtpPort = 465;

    /// <summary>The details of an account at Gmail: the name and address of the person, the fixed servers.</summary>
    public static AccountDetails Details(string name, string address, string cleanup = Cleanup.Off, string couponFolder = "", bool couponPromos = false) =>
        new(name, address, ImapHost, ImapPort, SmtpHost, SmtpPort, cleanup, couponFolder, couponPromos);
}

/// <summary>
/// Opens a mailbox once, read-only, and counts the unread mail in its inbox: what "Prüfen" and the check before saving need. It takes the address and password as typed (the account may not be saved yet) and
/// throws <see cref="MailServerException"/> with a stable code when the server is not usable. The password is never kept, logged or returned.
/// </summary>
public interface IMailboxProbe
{
    Task<int> UnreadAsync(string address, string password, CancellationToken ct);
}

/// <summary>The probe on <see cref="MailKitServer"/>, always against the fixed Gmail servers; <paramref name="options"/> is for test code only.</summary>
public sealed class MailKitProbe(MailServerOptions? options = null) : IMailboxProbe
{
    public async Task<int> UnreadAsync(string address, string password, CancellationToken ct)
    {
        var probe = new MailAccount(Guid.Empty, Guid.Empty, "", address, Gmail.ImapHost, Gmail.ImapPort, Gmail.SmtpHost, Gmail.SmtpPort, null);
        await using var server = await MailKitServer.ConnectAsync(probe, password, options, ct);
        var folders = await server.FoldersAsync(ct);
        return folders.FirstOrDefault(f => f.Role == "inbox")?.Unread ?? 0;
    }
}
