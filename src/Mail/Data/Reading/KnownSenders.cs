using Base.Data;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// Which senders have written to this person for a while, from Mail's copy: a mail that came in more than <see cref="Days"/> days ago from the same address, or from the same domain when that domain is not one where anybody gets
/// an address. Spam and trash do not count, and the day is the one the mailbox took the mail in, never the Date line a sender writes.
/// </summary>
public static class KnownSenders
{
    public const int Days = 30;

    // where anybody can have an address: there only the whole address is known
    private static readonly string[] Anybody =
    [
        "gmail.com", "googlemail.com", "gmx.de", "gmx.net", "gmx.at", "gmx.ch", "web.de", "t-online.de", "freenet.de", "outlook.com", "outlook.de", "hotmail.com", "hotmail.de", "live.com", "live.de", "msn.com",
        "yahoo.com", "yahoo.de", "icloud.com", "me.com", "mac.com", "aol.com", "proton.me", "protonmail.com", "pm.me", "posteo.de", "mailbox.org", "mail.de", "tutanota.com", "tuta.com", "zoho.com", "yandex.com",
    ];

    /// <param name="senders">The addresses in small letters.</param>
    /// <param name="mails">The mails asked about: they do not make their own sender known.</param>
    public static async Task<HashSet<string>> OfAsync(NpgsqlDataSource db, Guid owner, IEnumerable<string> senders, string[] mails, CancellationToken ct)
    {
        var asked = senders.Where(a => a.LastIndexOf('@') is > 0 and var at && at < a.Length - 1).Distinct(StringComparer.Ordinal).ToArray();
        if (asked.Length == 0) return [];
        var found = await db.QueryAsync("""
            with old as materialized (
              select distinct h.sender from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
              where h.owner_id = $1 and h.arrived < now() - make_interval(days => $4) and s.role not in ('junk', 'trash', 'sent', 'drafts') and h.gmail_id <> all($3))
            select a from unnest($2::text[]) a
            where exists (select 1 from old where old.sender = a or (split_part(old.sender, '@', 2) = split_part(a, '@', 2) and split_part(a, '@', 2) <> all($5)))
            """, static r => r.GetString(0), ct, owner, asked, mails, Days, Anybody);
        return [.. found];
    }
}
