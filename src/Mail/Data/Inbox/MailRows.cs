using Base.Core;

namespace Mail.Inbox;

/// <summary>
/// What a list of mail asks for. <paramref name="Place"/> is a role (<c>inbox</c>, <c>drafts</c>, <c>sent</c>, <c>trash</c>, <c>starred</c>) or the id of a folder; <paramref name="Filter"/> is
/// <c>all</c>, <c>unread</c>, <c>starred</c> or <c>attachments</c>; <paramref name="Search"/> is Gmail's search over all mail (the server answers it, not the cache); <paramref name="After"/> is the cursor of the previous page.
/// </summary>
public sealed record MailQuery(string Place, string? After = null, int Limit = PageRequest.DefaultLimit, string? Filter = null, string? Search = null)
{
    public static readonly string[] Filters = ["all", "unread", "starred", "attachments"];
    public const int MaxSearch = 200;
}

/// <summary>One line of a list: the head of a mail and its flags, with the snippet of at most 200 characters. The folder and the UID are the mail's address.</summary>
public sealed record MailRow(string FolderId, long Uid, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments);

/// <summary>A page of mail, whether a mailbox has been synced at all (else the page says to connect), and the unread number of the place (null when it has none).</summary>
public sealed record MailList(Page<MailRow> Items, bool Synced, int? Unread);

/// <summary>A folder as the folders page shows it.</summary>
public sealed record FolderRow(string Id, string Name, string Role, int Unread);
