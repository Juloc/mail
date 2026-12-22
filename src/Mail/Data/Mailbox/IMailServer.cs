namespace Mail.Data.Mailbox;

/// <summary>A folder of the mailbox. <see cref="Role"/> is one of inbox, drafts, sent, trash, all, starred, label. <see cref="Attributes"/> are the IMAP flags of the folder (e.g. "HasNoChildren, Marked"), for the log of a refused folder.
/// <see cref="Validity"/> is the folder's UIDVALIDITY: when it changes, every UID remembered before may name another mail (0: the server did not say).</summary>
public sealed record MailFolder(string Id, string Name, string Role, int Unread, string Attributes = "", uint Validity = 0);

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
    /// <summary>The newest mails of a folder with a UID below <paramref name="beforeUid"/> (<c>uint.MaxValue</c>: no limit), at most <paramref name="max"/>; returned oldest first. The sync walks back through a folder with it.</summary>
    Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct);
    /// <summary>
    /// The current UID in this folder of each of these mail ids (<see cref="MailHeader.GmailId"/>: Gmail's message id, else IMAP's EMAILID). An id that is not in the folder is left out; a server with neither kind of id
    /// finds nothing. A cached UID is only a memory (a server may renumber a folder), so what changes a mail asks here first (F2).
    /// </summary>
    Task<IReadOnlyDictionary<string, uint>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct);
    /// <summary>Gmail's own search (X-GM-RAW) over all mail.</summary>
    Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct);
    Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct);
    Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct);
    Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct);
    Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct);
    /// <summary>Removes mails for good: flags them deleted and expunges exactly these UIDs. The caller only does this in the trash folder (F2).</summary>
    Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct);
    Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct);
    Task SendAsync(OutgoingMail mail, CancellationToken ct);

    /// <summary>The inbox alone, as <see cref="FoldersAsync"/> lists it: what the round for the inbox asks, so that it does not count every folder of the mailbox each time.</summary>
    async Task<MailFolder?> InboxAsync(CancellationToken ct) => (await FoldersAsync(ct)).FirstOrDefault(f => f.Role == "inbox");

    /// <summary>
    /// Waits until the server tells of a change in this folder (new mail, mail removed, read or star changed), at most <paramref name="max"/>. True: something changed, also when it did since the folder was
    /// last opened by this connection; false: the time is over (a server connection may end a wait earlier than <paramref name="max"/> so as not to be hung up on). A server that cannot do this throws
    /// <c>mail.idle_unsupported</c>.
    /// </summary>
    Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) =>
        Task.FromException<bool>(new MailServerException("mail.idle_unsupported", "The mail server cannot tell about changes."));
}

/// <summary>A connected account and its owner: what the sync walks through.</summary>
public sealed record AccountRef(Guid OwnerId, Guid AccountId);

/// <summary>Opens one account of a person: reads the connection, unseals the app password with base's SecretBox (bound to the account's id), connects. Null when the person has no such account (not found and not yours look the same).</summary>
public interface IMailServerFactory
{
    Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct);

    /// <summary>Every connected account with its owner (for the sync worker).</summary>
    Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct);
}
