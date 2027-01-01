using Base.Core;
using Base.Service;

namespace Mail.Inbox;

/// <summary>One mail the search field suggests.</summary>
public sealed record MailHint(Guid Account, string GmailId, string From, string Subject, DateTimeOffset Arrived);

/// <summary>
/// The first mails of the person's own copy that hold what was typed in sender, subject or first words, newest first; trash, spam and drafts left out. The mailbox is never asked; what was typed goes to no log.
/// </summary>
[NoTool("the suggestions of the person's search field")]
public sealed class SuggestMails : Service<string, MailHint[]>
{
    public const int Most = 4;

    public override ServiceInfo Info => new(Op.Read, "mail.read");

    // $1 owner, $2 the words as a pattern, $3 how many; newest first by the list's index, so a common word ends early
    private const string Sql = """
        select h.account_id, h.gmail_id, h.from_text, h.subject, coalesce(h.arrived, h.date)
        from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where h.owner_id = $1 and s.role not in ('junk', 'trash', 'drafts') and h.gmail_id <> ''
          and (h.from_text ilike $2 or h.subject ilike $2 or h.snippet ilike $2)
        order by coalesce(h.arrived, h.date) desc, h.account_id desc, h.folder_id desc, h.uid desc
        limit $3
        """;

    protected override async ValueTask<Result<MailHint[]>> Run(Call<string> c)
    {
        var text = c.In.Trim();
        if (text.Length is < 2 or > 100) return Array.Empty<MailHint>();
        var pattern = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        // a mail may lie in several folders: asked for some more, then once each
        var rows = await c.Sql.QueryAsync(Sql, static r => new MailHint(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4)), c.Ct, c.UserId, pattern, Most * 3);
        return rows.DistinctBy(m => (m.Account, m.GmailId)).Take(Most).ToArray();
    }
}
