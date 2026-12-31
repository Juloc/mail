using Mail.Data.Mailbox;

namespace Mail.Reading;

/// <summary>The mails of a conversation a page shows: where to read each, how many older ones are left out, the folders they lie in, whether one of the shown mails lies in the inbox and whether the opened one lies in the trash.</summary>
public sealed record Picked(IReadOnlyList<ThreadRef> Refs, int Older, IReadOnlyList<FolderTag> Folders, bool InInbox = false, bool InTrash = false)
{
    /// <summary>
    /// One entry per mail (a mail in several folders is read once, from its best copy), newest first: the newest ten, or all, and always the one opened. Drafts, trash and spam stay out of a conversation unless the opened mail is one of them.
    /// </summary>
    public static Picked From(IEnumerable<MailCopy> copies, string openedId, bool all)
    {
        var mails = copies.Where(c => c.GmailId.Length > 0).GroupBy(c => c.GmailId, StringComparer.Ordinal)
            .Select(g => (Best: g.OrderBy(c => CachedMail.Rank(c.Role)).First(), Copies: g.ToList())).ToList();
        var openedRole = mails.FirstOrDefault(m => m.Best.GmailId == openedId).Best?.Role;
        var part = mails.Where(m => m.Best.GmailId == openedId || m.Best.Role is not ("drafts" or "trash" or "junk") || m.Best.Role == openedRole)
            .OrderByDescending(m => m.Best.Date).ThenByDescending(m => m.Best.GmailId, StringComparer.Ordinal).ToList();
        var shown = part.Take(all ? ConversationQuery.MaxAll : ConversationQuery.Newest).ToList();
        if (!shown.Any(m => m.Best.GmailId == openedId) && part.FirstOrDefault(m => m.Best.GmailId == openedId) is { Best: not null } opened) shown.Add(opened);
        var folders = shown.SelectMany(m => m.Copies).Where(c => c.Role is "inbox" or "sent" or "drafts" or "trash" or "starred" or "label" or "archive")
            .Select(c => new FolderTag(c.Role, c.Role == "label" ? c.FolderName : "")).Distinct().OrderBy(t => CachedMail.Rank(t.Role)).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new Picked([.. shown.Select(m => new ThreadRef(m.Best.FolderId, m.Best.Uid, m.Best.GmailId))], part.Count - shown.Count, folders, shown.Any(m => m.Copies.Any(c => c.Role == "inbox")), openedRole == "trash");
    }
}
