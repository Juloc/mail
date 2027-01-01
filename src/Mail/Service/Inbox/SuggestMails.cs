using Base.Core;
using Base.Service;

namespace Mail.Inbox;

/// <summary>One mail the search field suggests.</summary>
public sealed record MailHint(Guid Account, string GmailId, string From, string Subject, DateTimeOffset Arrived, string Thread = "");

/// <summary>
/// The first mails among the newest of the person's own copy that hold what was typed in sender, subject or first words, newest first; trash, spam and drafts left out. The mailbox is never asked; what was typed goes to no log.
/// </summary>
[NoTool("the suggestions of the person's search field")]
public sealed class SuggestMails : Service<string, MailHint[]>
{
    public const int Most = 4;

    public override ServiceInfo Info => new(Op.Read, "mail.read");

    /// <summary>How many of the newest mails are looked through: a word nobody wrote must not read 45,000 first lines while the person types.</summary>
    public const int Newest = 5000;

    // $1 owner, $2 the words as a pattern, $3 how many; the newest by the list's index
    private static readonly string Sql = $"""
        select h.account_id, h.gmail_id, h.from_text, h.subject, coalesce(h.arrived, h.date), h.thread_id
        from (select * from mail_header where owner_id = $1 order by coalesce(arrived, date) desc, account_id desc, folder_id desc, uid desc limit {Newest}) h
          join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where s.role not in ('junk', 'trash', 'drafts') and h.gmail_id <> ''
          and (h.from_text ilike $2 or h.subject ilike $2 or h.snippet ilike $2)
        order by coalesce(h.arrived, h.date) desc, h.account_id desc, h.folder_id desc, h.uid desc
        limit $3
        """;

    protected override async ValueTask<Result<MailHint[]>> Run(Call<string> c)
    {
        var text = c.In.Trim();
        if (text.Length is < 2 or > 100) return Array.Empty<MailHint>();
        var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        // a conversation is one line, and a mail may lie in several folders: asked for some more, then each once
        var rows = await c.Sql.QueryAsync(Sql, static r => new MailHint(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5)), c.Ct, c.UserId, pattern, Most * 5);
        return rows.DistinctBy(m => (m.Account, m.Thread.Length > 0 ? m.Thread : m.GmailId)).Take(Most).ToArray();
    }
}
