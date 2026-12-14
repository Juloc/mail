using Base.Accounts;
using Base.Core;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Mailboxes;

/// <summary>
/// "Prüfen": opens the mailbox read-only (through <see cref="IMailboxProbe"/>) and says how many mails are unread in the inbox, or why it did not work, as an error with a code that has a text
/// (<c>mailbox.auth_failed</c>, <c>mailbox.imap_disabled</c>, <c>mailbox.tls_failed</c>, <c>mailbox.unreachable</c>, <c>mailbox.failed</c>). A typed password is used as it is; without one the stored password of the person's own
/// account is opened (only for its owner). The password is never logged or returned, and no message names it.
/// </summary>
public sealed class MailboxChecker(AccountStore store, SecretBox box, IMailboxProbe probe, ILogger<MailboxChecker>? log = null)
{
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    /// <param name="accountId">The account being edited (its stored password is used when <paramref name="typed"/> is empty); null for a new one.</param>
    public async Task<Result<int>> CheckAsync(Guid owner, Guid? accountId, string address, string typed, CancellationToken ct)
    {
        var password = typed;
        if (password.Length == 0)
        {
            if (accountId is not { } id || await store.GetSealedAsync(owner, id, ct) is not { } sealedRow) return Error.Invalid("mailbox.password_needed", "Type the app password.");
            password = box.Decrypt(sealedRow.Secret, id) ?? "";
            if (password.Length == 0) return Error.Invalid("mailbox.secret_unreadable", "The stored app password cannot be read. Type it again.");
        }
        try { return await probe.UnreadAsync(address, password, ct); }
        catch (MailServerException e)
        {
            // the code and the kinds of the causes only (type names, the IMAP answer kind): never the address, the password or the server's words
            _log.LogInformation("A mailbox check failed: {Code} ({Causes})", e.Code, MailServerException.Kinds(e));
            var code = "mailbox." + e.Code.Replace("mail.", "", StringComparison.Ordinal);
            return Error.Invalid(Known.Contains(code) ? code : "mailbox.failed", "The mailbox could not be opened.");
        }
    }

    private static readonly HashSet<string> Known = ["mailbox.auth_failed", "mailbox.imap_disabled", "mailbox.tls_failed", "mailbox.unreachable", "mailbox.secret_unreadable"];
}
