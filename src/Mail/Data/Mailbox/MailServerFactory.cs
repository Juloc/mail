using Base.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Data.Mailbox;

/// <summary>
/// Opens the mailbox of a person: reads the stored connection, opens the sealed app password with base's <see cref="SecretBox"/> (bound to the person's id) and connects with <see cref="MailKitServer"/>.
/// The plain password exists only inside <see cref="OpenAsync"/>, on its way into the connection; it is never returned, stored or logged. <paramref name="options"/> is for test code only (it is how a test
/// accepts GreenMail's self-signed certificate); the app registers the factory without it, so certificates are always checked and no setting can change that.
/// </summary>
public sealed class MailServerFactory(AccountStore store, SecretBox box, ILogger? log = null, MailServerOptions? options = null) : IMailServerFactory
{
    private readonly ILogger _log = log ?? NullLogger.Instance;

    public async Task<IMailServer?> OpenAsync(Guid ownerId, CancellationToken ct)
    {
        var stored = await store.GetSealedAsync(ownerId, ct);
        if (stored is null) return null;
        var account = stored.Account;
        var password = box.Decrypt(stored.Secret, ownerId);
        if (password is null)
        {
            _log.LogWarning("The app password of mailbox owner {Owner} cannot be opened (another key or a damaged value).", ownerId);
            throw new MailServerException("mail.secret_unreadable", "The stored app password cannot be read. Connect the mailbox again.");
        }
        try { return await MailKitServer.ConnectAsync(account, password, options, ct); }
        catch (MailServerException e)
        {
            // the code and the server's name only: never the password, the address or the server's own words
            _log.LogWarning("Mailbox of owner {Owner} on {Host}:{Port} could not be opened: {Code}", ownerId, account.ImapHost, account.ImapPort, e.Code);
            throw;
        }
    }

    public Task<IReadOnlyList<Guid>> ConnectedOwnersAsync(CancellationToken ct) => store.ConnectedOwnersAsync(ct);
}
