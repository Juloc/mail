using Base.Core;

namespace Mail.Inbox;

/// <summary>
/// What a list of mail asks for. <paramref name="Place"/> is a role (<c>inbox</c>, <c>drafts</c>, <c>sent</c>, <c>trash</c>, <c>starred</c>) or the id of a folder. <paramref name="States"/> are of
/// <see cref="States"/>: every one named narrows the list (unread AND starred). <paramref name="Accounts"/> limits the list to these of the person's accounts (several widen it; all when null or empty; an id that is not
/// the person's finds nothing). <paramref name="From"/> and <paramref name="To"/> are days of the person's time zone, both inclusive, by the arrival at the server. <paramref name="Search"/> is Gmail's search over all
/// mail (the server answers it, not the cache); <paramref name="After"/> is the cursor of the previous page. <paramref name="Page"/> from 1 asks for that numbered page of <c>Limit</c> rows with the total of the
/// list instead (the cursor is not read; a page behind the last one is the last one); 0 is the cursor. <paramref name="Open"/> is the mail shown beside the list, for a numbered page only. <paramref name="Remembered"/>: a search may be answered by the person's last answer in memory and, when
/// it must be asked again, fails as an error after the reading time limit (the list beside an opened mail).
/// <paramref name="Threads"/>: a numbered page shows one row per conversation (account, folder and thread; a mail without a thread number is its own). Not for drafts, starred and searches, which are about single mails.
/// </summary>
public sealed record MailQuery(string Place, string? After = null, int Limit = PageRequest.DefaultLimit, IReadOnlyList<string>? States = null, string? Search = null, IReadOnlyList<Guid>? Accounts = null, DateOnly? From = null, DateOnly? To = null, bool Remembered = false, string Sort = MailSort.Date, bool Ascending = false, int Page = 0, OpenMail? Open = null, bool Threads = false)
{
    public const string Unread = "unread", Starred = "starred", Attachments = "attachments";
    public static readonly string[] AllStates = [Unread, Starred, Attachments];
    /// <summary>The place that is a folder and never a role: its id behind a slash.</summary>
    public static string Folder(string id) => "/" + id;

    public const int MaxSearch = 200, MaxAccounts = 20;
}

/// <summary>
/// The mail opened beside a numbered list: reading it must not take it out of a list of unread mails. <paramref name="Locate"/>: when the page asked does not hold it, the answer is the page that does.
/// </summary>
public sealed record OpenMail(Guid Account, string Id, bool Locate);

/// <summary>
/// The order of a list: by a header the person clicked. <see cref="Date"/> is the order without any word about it (newest first). A text sorts by its first <see cref="KeyLength"/> letters, lower case, as the row shows it
/// (the sender's name, else the address); mails with the same word stand newest first, whichever way the words go.
/// </summary>
public static class MailSort
{
    public const string Date = "date", From = "from", Subject = "subject", Account = "account";
    public static readonly string[] All = [Date, From, Subject, Account];
    public const int KeyLength = 60;
    /// <summary>What <see cref="From"/> means where the list shows whom a mail went to (sent, drafts): the first recipient as the row writes it. Never chosen by a request.</summary>
    public const string Recipient = "to";
}

/// <summary>One line of a list: the head of a mail and its flags, with the snippet of at most 200 characters. The account and the mail's lasting id open its page (no id: no link), the row id is what a selection or a row's menu names it with (a row without one cannot be chosen); the account's name is for the small chip. In a list of conversations the row is the newest mail of its conversation in that folder, with <c>Seen</c>, <c>Starred</c> and <c>HasAttachments</c> said for all of them there, <c>Count</c> the conversation's mails (also those of other folders, not the trash) and <c>HoldsOpen</c> whether the opened mail is one of them. <c>Date</c> is shown; <c>Arrived</c> (when the server took the mail in, where known) is what the list sorts by.</summary>
public sealed record MailRow(string FolderId, long Uid, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments, Guid AccountId = default, string AccountName = "", string GmailId = "", Guid RowId = default, DateTimeOffset? Arrived = null, string SortText = "", string To = "", int Count = 0, bool HoldsOpen = false);

/// <summary>An account of the person as a chip of the list: its id and the name (or address) it is shown with.</summary>
public sealed record AccountChip(Guid Id, string Label);

/// <summary>A page of mail, whether a mailbox has been synced at all (else the page says to connect), and the unread number of the place (null when it has none), and the person's accounts for the account filter. A numbered page also has the <c>Total</c> of rows with the filters and its page <c>Number</c>; <c>Pane</c> is the person's <see cref="Arrangement"/>, read in the same trip.</summary>
public sealed record MailList(Page<MailRow> Items, bool Synced, int? Unread, IReadOnlyList<AccountChip>? Accounts = null, IReadOnlyList<string>? Missing = null, long Total = 0, int Number = 1, bool More = false, string Pane = Arrangement.Right);

/// <summary>
/// One hit of a search as the person's kept answer holds it: which mail (the account and its lasting id, else the folder and number), the moment it is ordered by (from Mail's copy, or between its neighbours) and, only for a mail
/// the copy does not hold, its head once read. The rows of a page are read when the page is asked, so they say what Mail knows then.
/// </summary>
public sealed class SearchEntry(Guid account, string gmailId, string folderId, long uid, DateTimeOffset at, MailRow? row = null)
{
    public Guid Account => account;
    public string GmailId => gmailId;
    public string FolderId => folderId;
    public long Uid => uid;
    public DateTimeOffset At => at;
    public MailRow? Row { get; set; } = row;
}

/// <summary>A search as it was answered: the hits newest first (at most <see cref="Most"/>), whether there are more, the accounts whose Gmail did not answer, and the person's accounts.</summary>
public sealed record SearchAnswer(IReadOnlyList<SearchEntry> Hits, bool More, IReadOnlyList<string>? Missing, IReadOnlyList<AccountChip> Accounts)
{
    public const int Most = 1000;
}

/// <summary>A folder as the question "Verschieben nach" shows it.</summary>
public sealed record FolderRow(string Id, string Name, string Role, int Unread, Guid AccountId = default, string AccountName = "");

/// <summary>Which folders: all accounts' together, or those of one account.</summary>
public sealed record FolderQuery(Guid? Account = null);
