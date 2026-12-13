namespace Mail.Data.Mailbox;

/// <summary>A folder of the mailbox. <see cref="Role"/> is one of inbox, drafts, sent, trash, all, starred, label.</summary>
public sealed record MailFolder(string Id, string Name, string Role, int Unread);

/// <summary>The head of one mail, as the list and the cache keep it: no text beyond a short snippet (DECISIONS 5).</summary>
public sealed record MailHeader(string FolderId, uint Uid, string GmailId, string ThreadId, string From, string Subject,
    DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments, long Size);

/// <summary>A whole mail, read from the server for one request and never stored.</summary>
public sealed record MailBody(MailHeader Header, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string? Text, string? Html,
    IReadOnlyList<MailAttachment> Attachments);

public sealed record MailAttachment(string PartId, string Name, string ContentType, long Size);

public sealed record OutgoingFile(string Name, string ContentType, byte[] Data);

public sealed record OutgoingMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc,
    string Subject, string Text, string? InReplyTo, IReadOnlyList<OutgoingFile> Files);

/// <summary>
/// The one door to a person's mailbox (IMAP and SMTP). One instance per request or per sync round, opened by <see cref="IMailServerFactory"/>.
/// The AI's reads pass <c>markSeen: false</c>, so a mail it reads stays unread (DECISIONS 8).
/// </summary>
public interface IMailServer : IAsyncDisposable
{
    Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct);
    Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct);
    /// <summary>Gmail's own search (X-GM-RAW) over all mail.</summary>
    Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct);
    Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct);
    Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct);
    Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct);
    Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct);
    Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct);
    Task SendAsync(OutgoingMail mail, CancellationToken ct);
}

/// <summary>Opens the mailbox of a person: reads the connection, unseals the app password with base's SecretBox, connects. Null when the person has no mailbox connected.</summary>
public interface IMailServerFactory
{
    Task<IMailServer?> OpenAsync(Guid ownerId, CancellationToken ct);

    /// <summary>The people who have a mailbox connected (for the sync worker).</summary>
    Task<IReadOnlyList<Guid>> ConnectedOwnersAsync(CancellationToken ct);
}
