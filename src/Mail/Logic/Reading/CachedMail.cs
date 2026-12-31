using Base.Data;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Reading;

/// <summary>A place Mail's copy of the headers knows a mail at; <c>Date</c> is when it arrived (the Date header while that is unknown).</summary>
public sealed record MailCopy(string FolderId, uint Uid, string GmailId, string ThreadId, DateTimeOffset Date, string Role, string FolderName, bool Seen = true, bool Starred = false);

/// <summary>An account of the person and the copies of one mail and its conversation there.</summary>
/// <param name="Other">The account is at a server that is not Gmail: nothing there confirms who sent a mail.</param>
public sealed record CachedConversation(string Address, string AccountName, IReadOnlyList<MailCopy> Copies, bool Other = false);

/// <summary>What the reading page, the download and a reply ask Mail's own copy: where a mail and its conversation lie. Every statement names the owner (DATA-03).</summary>
public static class CachedMail
{
    // $1 owner, $2 account, $3 the mail id. No row at all: the account is not the person's. A row without a folder: the account is, the mail is not in the copy.
    private const string OfSql = """
        with wanted as (select distinct thread_id from mail_header where owner_id = $1 and account_id = $2 and gmail_id = $3 and thread_id <> '')
        select a.address, coalesce(nullif(a.name, ''), a.address), c.folder_id, c.uid, c.gmail_id, c.thread_id, c.date, c.role, c.name, c.seen, c.starred, a.kind
        from mail_account a
        left join lateral (
          select h.folder_id, h.uid, h.gmail_id, h.thread_id, coalesce(h.arrived, h.date) as date, s.role, s.name, h.seen, h.starred
          from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          where h.owner_id = a.owner_id and h.account_id = a.id and (h.gmail_id = $3 or h.thread_id in (select thread_id from wanted))
          order by coalesce(h.arrived, h.date) desc limit 2000
        ) c on true
        where a.owner_id = $1 and a.id = $2
        """;

    // $1 owner, $2 account, $3 the conversation
    private const string ThreadSql = """
        select h.folder_id, h.uid, h.gmail_id, h.thread_id, coalesce(h.arrived, h.date), s.role, s.name, h.seen, h.starred
        from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where h.owner_id = $1 and h.account_id = $2 and h.thread_id = $3
        order by coalesce(h.arrived, h.date) desc limit 2000
        """;

    private static MailCopy Copy(NpgsqlDataReader r, int at) =>
        new(r.GetString(at), (uint)r.GetInt64(at + 1), r.GetString(at + 2), r.GetString(at + 3), r.GetFieldValue<DateTimeOffset>(at + 4), r.GetString(at + 5), r.GetString(at + 6), r.GetBoolean(at + 7), r.GetBoolean(at + 8));

    /// <summary>The copies of this mail and of its conversation, or null when the account is not one of the person's.</summary>
    public static async Task<CachedConversation?> OfAsync(NpgsqlDataSource db, Guid owner, Guid account, string mailId, CancellationToken ct)
    {
        var rows = await db.QueryAsync(OfSql, static r => (Address: r.GetString(0), Name: r.GetString(1), Copy: r.IsDBNull(2) ? null : Copy(r, 2), Kind: r.GetString(11)), ct, owner, account, mailId);
        return rows.Count == 0 ? null : new CachedConversation(rows[0].Address, rows[0].Name, [.. rows.Select(x => x.Copy).OfType<MailCopy>()], rows[0].Kind == AccountKind.Other);
    }

    public static async Task<IReadOnlyList<MailCopy>> ThreadAsync(NpgsqlDataSource db, Guid owner, Guid account, string threadId, CancellationToken ct) =>
        await db.QueryAsync(ThreadSql, static r => Copy(r, 0), ct, owner, account, threadId);

    /// <summary>The mails of these copies that the person wrote: those that lie in the sent folder. The From line alone says nothing, anyone can write any address there.</summary>
    public static HashSet<string> SentOf(IEnumerable<MailCopy> copies) => copies.Where(c => c.Role == "sent").Select(c => c.GmailId).ToHashSet(StringComparer.Ordinal);

    /// <summary>Which copy of a mail counts when it lies in several folders: the inbox first, then sent, a label, anything else; drafts, trash and spam last.</summary>
    public static int Rank(string role) => role switch { "inbox" => 0, "sent" => 1, "label" => 2, "drafts" => 4, "trash" => 5, "junk" => 6, _ => 3 };

    /// <summary>Where to look for one mail: its best copy, else "wherever all mail lies" (a mail the copy does not hold, such as an old search hit).</summary>
    public static ThreadRef RefOf(IEnumerable<MailCopy> copies, string mailId) =>
        copies.Where(c => c.GmailId == mailId).OrderBy(c => Rank(c.Role)).FirstOrDefault() is { } c ? new ThreadRef(c.FolderId, c.Uid, mailId) : new ThreadRef("", 0, mailId);
}
