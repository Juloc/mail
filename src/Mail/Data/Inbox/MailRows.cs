using Base.Core;

namespace Mail.Inbox;

/// <summary>
/// What a list of mail asks for. <paramref name="Place"/> is a role (<c>inbox</c>, <c>drafts</c>, <c>sent</c>, <c>trash</c>, <c>starred</c>) or the id of a folder; <paramref name="Filter"/> is
/// <c>all</c>, <c>unread</c>, <c>starred</c> or <c>attachments</c>; <paramref name="Search"/> is Gmail's search over all mail (the server answers it, not the cache); <paramref name="After"/> is the cursor of the previous page; <paramref name="Account"/> limits the list to one of the person's accounts (all of them when null).
/// </summary>
public sealed record MailQuery(string Place, string? After = null, int Limit = PageRequest.DefaultLimit, string? Filter = null, string? Search = null, Guid? Account = null)
{
    public static readonly string[] Filters = ["all", "unread", "starred", "attachments"];
    public const int MaxSearch = 200;
}

/// <summary>One line of a list: the head of a mail and its flags, with the snippet of at most 200 characters. The account and the mail's lasting id open its page (no id: no link), the row id is what a selection or a row's menu names it with (a row without one cannot be chosen); the account's name is for the small chip. <c>Date</c> is shown; <c>Arrived</c> (when the server took the mail in, where known) is what the list sorts by.</summary>
public sealed record MailRow(string FolderId, long Uid, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments, Guid AccountId = default, string AccountName = "", string GmailId = "", Guid RowId = default, DateTimeOffset? Arrived = null);

/// <summary>An account of the person as a chip of the list: its id and the name (or address) it is shown with.</summary>
public sealed record AccountChip(Guid Id, string Label);

/// <summary>A page of mail, whether a mailbox has been synced at all (else the page says to connect), and the unread number of the place (null when it has none), and the person's accounts for the chips.</summary>
public sealed record MailList(Page<MailRow> Items, bool Synced, int? Unread, IReadOnlyList<AccountChip>? Accounts = null);

/// <summary>A folder as the folders page shows it.</summary>
public sealed record FolderRow(string Id, string Name, string Role, int Unread, Guid AccountId = default, string AccountName = "");

/// <summary>Which folders: all accounts' together, or those of one account.</summary>
public sealed record FolderQuery(Guid? Account = null);
