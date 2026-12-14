namespace Mail.Data.Mailbox;

/// <summary>
/// The mail server could not be used. <see cref="Code"/> is stable (CODE-04): <c>mail.auth_failed</c> (address or app password refused), <c>mail.imap_disabled</c> (Google says IMAP is switched off), <c>mail.tls_failed</c> (the certificate or the encryption is not accepted),
/// <c>mail.unreachable</c> (no connection), <c>mail.secret_unreadable</c> (the stored password cannot be opened), <c>mail.folder_missing</c>, <c>mail.failed</c> (anything else). The message never holds the password,
/// and neither does the inner exception chain this class sets.
/// </summary>
public sealed class MailServerException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
