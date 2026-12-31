using Base.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Data.Mailbox;

/// <summary>
/// Opens the mailbox of a person: reads the stored connection, opens the sealed password with base's <see cref="SecretBox"/> (bound to the account's id) and connects with <see cref="MailKitServer"/>.
/// The plain password exists only inside <see cref="OpenAsync"/>, on its way into the connection; it is never returned, stored or logged. <paramref name="options"/> is for test code only (it is how a test
/// accepts GreenMail's self-signed certificate); the app registers the factory without it, so certificates are always checked and no setting can change that.
/// </summary>
public sealed class MailServerFactory(AccountStore store, SecretBox box, ILogger? log = null, MailServerOptions? options = null) : IMailServerFactory
{
    private readonly ILogger _log = log ?? NullLogger.Instance;

    public async Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        var stored = await store.GetSealedAsync(ownerId, accountId, ct);
        if (stored is null) return null;
        var account = stored.Account;
        var password = box.Decrypt(stored.Secret, accountId);
        if (password is null)
        {
            _log.LogWarning("The password of account {Account} cannot be opened (another key or a damaged value).", accountId);
            throw new MailServerException("mail.secret_unreadable", "The stored password cannot be read. Connect the mailbox again.");
        }
        try { return await MailKitServer.ConnectAsync(account, password, options, ct); }
        catch (MailServerException e)
        {
            // the code and the kind of mailbox only: never the password, the address, the server's name (often the person's own domain) or the server's own words
            _log.LogWarning("Account {Account} ({Kind}, port {Port}) could not be opened: {Code}", accountId, account.Kind, account.ImapPort, e.Code);
            throw;
        }
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => store.ConnectedAccountsAsync(ct);
}
