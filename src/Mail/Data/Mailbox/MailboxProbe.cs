namespace Mail.Data.Mailbox;

/// <summary>
/// Opens a mailbox once, read-only, and counts the unread mail in its inbox: what "Prüfen" and the check before saving need. It takes the settings and the password as typed (the account may not be saved yet) and
/// throws <see cref="MailServerException"/> with a stable code when a server is not usable; a fault of the outgoing server has a code that begins with <c>mail.out_</c>. The password is never kept, logged or returned.
/// </summary>
public interface IMailboxProbe
{
    Task<int> UnreadAsync(MailAccount mailbox, string password, CancellationToken ct);
}

/// <summary>
/// The probe on <see cref="MailKitServer"/>: the incoming server of the given settings, and for a mailbox at another server the outgoing one too (signed in, nothing sent), so a mail does not fail only when it is written.
/// <paramref name="options"/> is for test code only.
/// </summary>
public sealed class MailKitProbe(MailServerOptions? options = null) : IMailboxProbe
{
    public async Task<int> UnreadAsync(MailAccount mailbox, string password, CancellationToken ct)
    {
        int unread;
        await using (var server = await MailKitServer.ConnectAsync(mailbox, password, options, ct))
            unread = (await server.InboxAsync(ct))?.Unread ?? 0;
        if (mailbox.Kind == AccountKind.Other) await MailKitServer.CheckOutgoingAsync(mailbox, password, options, ct);
        return unread;
    }
}
