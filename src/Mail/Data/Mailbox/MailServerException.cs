namespace Mail.Data.Mailbox;

/// <summary>
/// The mail server could not be used. <see cref="Code"/> is stable (CODE-04): <c>mail.auth_failed</c> (address or app password refused), <c>mail.imap_disabled</c> (Google says IMAP is switched off), <c>mail.tls_failed</c> (the certificate or the encryption is not accepted),
/// <c>mail.unreachable</c> (no connection), <c>mail.secret_unreadable</c> (the stored password cannot be opened), <c>mail.folder_missing</c>, <c>mail.imap_command</c> (the server said NO or BAD to a command; see <see cref="Kinds"/>), <c>mail.imap_protocol</c> (an answer that could not be read), <c>mail.idle_unsupported</c> (the server cannot wait for changes; never shown to a person), <c>mail.failed</c> (anything else). The message never holds the password,
/// and neither does the inner exception chain this class sets.
/// </summary>
public sealed class MailServerException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    /// <summary>The kinds of what caused <paramref name="e"/>, for a log line: the type names down the chain and, for an IMAP command, whether the server said NO or BAD. Never a message text (it may name the address).</summary>
    public static string Kinds(Exception e)
    {
        var kinds = new List<string>();
        for (var x = e.InnerException; x is not null && kinds.Count < 4; x = x.InnerException)
            kinds.Add(x is MailKit.Net.Imap.ImapCommandException c ? $"{x.GetType().Name}:{c.Response}" : x.GetType().Name);
        return kinds.Count == 0 ? "-" : string.Join(" < ", kinds);
    }
}
