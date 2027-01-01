namespace Mail.Data.Mailbox;

/// <summary>A folder of the mailbox. <see cref="Role"/> is one of inbox, drafts, sent, trash, all, starred, label. <see cref="Attributes"/> are the IMAP flags of the folder (e.g. "HasNoChildren, Marked"), for the log of a refused folder.
/// <see cref="Validity"/> is the folder's UIDVALIDITY: when it changes, every UID remembered before may name another mail (0: the server did not say).</summary>
public sealed record MailFolder(string Id, string Name, string Role, int Unread, string Attributes = "", uint Validity = 0);

/// <summary>The head of one mail, as the list and the cache keep it: no text beyond a short snippet (DECISIONS 5). <see cref="Date"/> is what the sender wrote; <see cref="Arrived"/> is when the server took the mail in
/// (IMAP INTERNALDATE, null when not asked): lists and conversations sort by that.</summary>
public sealed record MailHeader(string FolderId, uint Uid, string GmailId, string ThreadId, string From, string Subject,
    DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments, long Size, DateTimeOffset? Arrived = null, string To = "");

/// <summary>The UIDs of the unread and of the starred mails of a folder, with the folder's UIDVALIDITY they belong to.</summary>
public sealed record FolderMarks(uint Validity, IReadOnlyList<uint> Unseen, IReadOnlyList<uint> Starred);

/// <summary>The UIDs of a folder a search found, with the folder's UIDVALIDITY they belong to.</summary>
public sealed record FolderHits(uint Validity, IReadOnlyList<uint> Uids);

/// <summary>What a mail says about leaving its mailing list: the headers List-Unsubscribe and List-Unsubscribe-Post as they stand, or null. <paramref name="Authentication"/> is the TOPMOST Authentication-Results header alone:
/// the receiving server puts its own on top, whatever the sender wrote lies below.</summary>
public sealed record ListHeaders(string? Unsubscribe, string? Post, string? Authentication = null);

/// <summary>A whole mail, read from the server; only <c>MailTexts</c> keeps it, sealed. <see cref="ReplyTo"/>: where its sender wants the answer, when the mail says so.</summary>
public sealed record MailBody(MailHeader Header, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string? Text, string? Html,
    IReadOnlyList<MailAttachment> Attachments, IReadOnlyList<string>? ReplyTo = null, string? MessageId = null, IReadOnlyList<string>? References = null, string? InReplyTo = null);

public sealed record MailAttachment(string PartId, string Name, string ContentType, long Size);

/// <summary>The days a search is limited to, both inclusive, by the arrival at the server. The server may answer a little more (its days are in another time zone): the caller cuts exactly.</summary>
public sealed record SearchDays(DateOnly? From, DateOnly? To);

/// <summary>A hit of a search: where it was found and its lasting id.</summary>
public sealed record SearchHit(string FolderId, uint Uid, string GmailId);

/// <summary>What a search is narrowed to. <see cref="Days"/> are the server's days (a day wider, cut exactly by the caller); <see cref="Since"/> and <see cref="Before"/> are the exact instants, which Gmail's own question takes.</summary>
public sealed record SearchFilter(SearchDays? Days = null, DateTimeOffset? Since = null, DateTimeOffset? Before = null, bool Unread = false, bool Starred = false, bool Attachments = false)
{
    /// <summary>The person's words with the filters in Gmail's language; the words stay in brackets, so an "OR" of theirs does not loosen a filter.</summary>
    public string Added(string query)
    {
        var terms = new List<string>();
        if (Unread) terms.Add("is:unread");
        if (Starred) terms.Add("is:starred");
        if (Attachments) terms.Add("has:attachment");
        if (Since is { } since) terms.Add("after:" + (since.ToUnixTimeSeconds() - 1));
        if (Before is { } before) terms.Add("before:" + before.ToUnixTimeSeconds());
        return terms.Count == 0 ? query : "(" + query + ") " + string.Join(' ', terms);
    }
}

/// <summary>What the pool of ready connections needs of a connection besides the mailbox itself.</summary>
public interface IPooledServer : IMailServer
{
    /// <summary>Whether the connection still looks open (nothing is asked of the server).</summary>
    bool Usable { get; }
    /// <summary>How many commands this connection has sent since it was made.</summary>
    int Questions { get; }
    /// <summary>A cheap question that keeps the connection alive and shows that it still answers.</summary>
    Task NoopAsync(CancellationToken ct);
    /// <summary>Learns the folders, so the first question of a person finds them ready.</summary>
    Task PrepareAsync(CancellationToken ct);
    /// <summary>The folders are asked again at the next need.</summary>
    void ForgetFolders();
    /// <summary>Drops the password from memory; a connection without it cannot send.</summary>
    void ForgetPassword();
}

/// <summary>A mail to read, by its lasting id (<see cref="MailHeader.GmailId"/>): the folder and the UID say where Mail's copy saw it last and are only a hint. An empty folder means "wherever all mail lies".</summary>
public sealed record ThreadRef(string FolderId, uint Uid, string GmailId);

/// <summary>A mail of a conversation: its id and when it arrived at the server (IMAP INTERNALDATE).</summary>
public sealed record ThreadMember(string GmailId, DateTimeOffset Date);

/// <summary>A file of a mail: its part, name, type and size (of the decoded file, about), and whether the HTML of the mail shows it as a picture (<c>cid:</c>).</summary>
public sealed record ThreadFile(string PartId, string Name, string ContentType, long Size, bool Inline = false);

/// <summary>A small picture the HTML of a mail names by <c>cid:</c>, with its bytes.</summary>
public sealed record InlinePicture(string ContentId, string ContentType, byte[] Data);

/// <summary>One mail of a conversation as it is read for a page: the head, the recipients, the text and HTML parts, the list of its files (never their bytes) and the pictures its HTML shows. <see cref="TooBig"/>: the mail is too large to read.
/// <see cref="Partial"/>: kept on the server without all of its own pictures (DECISIONS 74). /// <see cref="Sent"/>: the server says it is a mail the person sent (Gmail's label "\Sent", or it was read from the sent folder). <see cref="Authentication"/>: the topmost Authentication-Results header, as it came. <see cref="Spam"/>: read from the spam folder. <see cref="Arrived"/>: when the server took it in; the header's date is whatever the sender wrote. Never stored.</summary>
public sealed record ThreadMail(MailHeader Header, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string? Text, string? Html,
    IReadOnlyList<ThreadFile> Files, IReadOnlyList<InlinePicture> Pictures, bool TooBig = false, bool Sent = false, IReadOnlyList<string>? ReplyTo = null, DateTimeOffset? Arrived = null, IReadOnlyList<string>? Bcc = null, string? MessageId = null, IReadOnlyList<string>? References = null, string? InReplyTo = null,
    string? Authentication = null, bool Spam = false, bool Partial = false);

/// <summary>One file read for a download.</summary>
public sealed record MailFile(string Name, string ContentType, byte[] Data);

public sealed record OutgoingFile(string Name, string ContentType, byte[] Data);

public sealed record OutgoingMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc,
    string Subject, string Text, string? InReplyTo, IReadOnlyList<OutgoingFile> Files, string? MessageId = null, IReadOnlyList<string>? References = null)
{
    /// <summary>What the writing window was called when it left (a <c>ComposeRequest</c> mode), so taking it back opens it under that name again; null: written elsewhere. Never sent.</summary>
    public string? WrittenAs { get; init; }
}

/// <summary>
/// The one door to a person's mailbox (IMAP and SMTP), at Gmail or at any other server. One instance per request or per sync round, opened by <see cref="IMailServerFactory"/>.
/// The AI's reads pass <c>markSeen: false</c>, so a mail it reads stays unread (DECISIONS 8).
/// </summary>
public interface IMailServer : IAsyncDisposable
{
    /// <summary>Whether the server is Gmail: it files sent mail by itself and keeps every mail under "all mail". Anywhere else Mail files the copy (<see cref="KeepSentAsync"/>) and archives into a folder.</summary>
    bool IsGmail { get; }
    Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct);
    Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct);
    /// <summary>When the server took in each of these mails of a folder (IMAP INTERNALDATE), by UID, asking for nothing else of them; a UID that is not there is left out.</summary>
    Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct);
    /// <summary>The newest mails of a folder with a UID below <paramref name="beforeUid"/> (<c>uint.MaxValue</c>: no limit), at most <paramref name="max"/>; returned oldest first. The sync walks back through a folder with it.</summary>
    Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct);
    /// <summary>
    /// The current UIDs in this folder of each of these mail ids (<see cref="MailHeader.GmailId"/>: Gmail's message id, else IMAP's EMAILID, else a made one), lowest first: a folder may hold the same mail more than once, and what changes
    /// a mail changes every copy. An id that is not in the folder is left out; a server that knows no ids of its own and whose mails carry no head to make one from finds nothing. A cached UID is only a memory (a server may renumber a folder), so what changes a mail asks here first (F2).
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct);
    /// <summary>
    /// Several mails of a conversation for the reading page, without downloading attachments: the structure first, then only the text and HTML parts and the pictures the HTML names by <c>cid:</c> (at most 30 and 2 MB a mail). A mail
    /// of too many or too deeply nested parts is <see cref="ThreadMail.TooBig"/>. Read-only, so nothing is marked. A mail is taken only when it carries the asked id: in the folder named, else in all mail. A mail that is nowhere is left out. The header of each result names the folder and UID it was read at.
    /// </summary>
    Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct);
    /// <summary>The ids and arrival times of every mail of a conversation the server knows, wherever it lies (Gmail: all mail, without drafts, trash and spam). Empty on a server that has no conversations.</summary>
    Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct);
    /// <summary>One file of one mail, found as <see cref="ReadThreadAsync"/> finds it; null when there is no such mail or the part is no file of it.</summary>
    Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct);
    /// <summary>The role of every folder by its id (see <see cref="MailFolder.Role"/>), without asking for any counts: where All Mail and the trash are, and what a folder that Mail's copy does not keep is.</summary>
    Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct);
    /// <summary>Which mails of a folder are unread and which are starred now, by the folder's current numbers: two questions, however large the folder is.</summary>
    Task<FolderMarks> MarksAsync(string folderId, CancellationToken ct);
    /// <summary>Which mails with a UID from <paramref name="fromUid"/> to <paramref name="toUid"/> have the header List-Unsubscribe (a mailing list): one question, no mail is read.</summary>
    Task<FolderHits> UnsubscribableAsync(string folderId, uint fromUid, uint toUid, CancellationToken ct);
    /// <summary>Makes a folder (a label on Gmail) of this name at the top and answers it. Throws when the server does not.</summary>
    Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct);
    /// <summary>The list headers of one mail; nothing else of it is read.</summary>
    Task<ListHeaders> ListHeadersAsync(string folderId, uint uid, CancellationToken ct);
    /// <summary>The heads of exactly these UIDs of a folder; a UID that is not there is left out.</summary>
    Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct);
    /// <summary>
    /// Gmail's labels (X-GM-LABELS) of each of these mails, by UID, with the label of this folder, which Gmail itself leaves out: <c>\Inbox</c>, <c>\Important</c> and other system labels, or the id of a label folder.
    /// Empty on a server that is not Gmail.
    /// </summary>
    Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct);
    /// <summary>Puts these labels on the mails (the ones <see cref="LabelsAsync"/> gave); nothing is taken off.</summary>
    Task AddLabelsAsync(string folderId, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct);
    /// <summary>Gmail's own search (X-GM-RAW) over all mail, limited to the days when given.</summary>
    Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null);
    /// <summary>A search as <see cref="SearchAsync"/> asks it, with the filters in the question, answered by the ids of the hits alone (newest first).</summary>
    Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct);
    Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct);
    Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct);
    Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct);
    Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct);
    /// <summary>Removes mails for good: flags them deleted and expunges exactly these UIDs. The caller only does this in the trash folder (F2).</summary>
    Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct);
    Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct);
    /// <summary>Sends the mail. A failure is a <see cref="MailSendException"/> that says whether it may be tried again.</summary>
    Task SendAsync(OutgoingMail mail, CancellationToken ct);
    /// <summary>Puts the copy of a mail that was sent into the sent folder; nothing on Gmail, which does that itself.</summary>
    Task KeepSentAsync(OutgoingMail mail, CancellationToken ct);
    /// <summary>Whether the mailbox holds a sent mail with this Message-ID (Gmail: all mail; else the sent folder). Throws when it cannot be looked: "no" is only ever an answer of the server.</summary>
    Task<bool> WasSentAsync(string messageId, CancellationToken ct);

    /// <summary>The inbox alone, as <see cref="FoldersAsync"/> lists it: what the round for the inbox asks, so that it does not count every folder of the mailbox each time.</summary>
    Task<MailFolder?> InboxAsync(CancellationToken ct);
    /// <summary>
    /// Waits until the server tells of a change in this folder (new mail, mail removed, read or star changed), at most <paramref name="max"/>. True: something changed, also when it did since the folder was
    /// last opened by this connection; false: the time is over (a server connection may end a wait earlier than <paramref name="max"/> so as not to be hung up on). A server that cannot do this throws
    /// <c>mail.idle_unsupported</c>.
    /// </summary>
    Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct);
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
