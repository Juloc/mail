using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;

namespace Mail.Inbox;

/// <summary>
/// One page of a person's mail from the cache, newest first, by cursor (LIST-01): the place (role or folder), the filter, 50 a page. With a search text it asks the server's own search (Gmail's, over all mail) instead
/// of the cache; that answer is one page without a next one. Only the caller's rows: every statement names the owner (DATA-01, DATA-03), and the search opens the caller's own mailbox. Statements of a place that is no
/// place of the person answer an empty list. The starred place is the starred mail of the inbox and of sent mail (a label would show a mail a second time).
/// </summary>
public sealed class ListMail(IServiceProvider services) : Service<MailQuery, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    // $1 owner, $2 limit + 1, $3 filter, $4 place, $5 first page, $6..$8 the cursor (date, folder, uid). The order is the index's: date, folder, uid, all newest first.
    private const string ListSql = """
        select h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments
        from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.folder_id = h.folder_id
        where h.owner_id = $1
          and (($4 = 'starred' and h.starred and s.role in ('inbox', 'sent')) or ($4 <> 'starred' and (s.role = $4 or s.folder_id = $4)))
          and ($3 = 'all' or ($3 = 'unread' and not h.seen) or ($3 = 'starred' and h.starred) or ($3 = 'attachments' and h.has_attachments))
          and ($5 or (h.date, h.folder_id, h.uid) < ($6, $7, $8))
        order by h.date desc, h.folder_id desc, h.uid desc
        limit $2
        """;

    private const string UnreadSql = "select coalesce(sum(unread), 0)::int from mail_sync where owner_id = $1 and (role = $2 or folder_id = $2)";
    private const string SyncedSql = "select count(*)::int from mail_sync where owner_id = $1";

    private static string CursorOf(MailRow r) => Cursor.Encode(r.Date.ToString("O", System.Globalization.CultureInfo.InvariantCulture), r.FolderId, r.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static bool TryAfter(string? after, out DateTimeOffset date, out string folder, out long uid)
    {
        (date, folder, uid) = (default, "", 0);
        return Cursor.TryDecode(after, 3, out var p)
            && DateTimeOffset.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out date)
            && long.TryParse(p[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid) && ((folder = p[1]) is not null);
    }

    protected override async ValueTask<Result<MailList>> Run(Call<MailQuery> c)
    {
        var limit = Math.Clamp(c.In.Limit, 1, PageRequest.MaxLimit);                       // a limit is never trusted (LIST-01)
        var filter = MailQuery.Filters.Contains(c.In.Filter) ? c.In.Filter! : "all";
        var place = string.IsNullOrWhiteSpace(c.In.Place) ? "inbox" : c.In.Place.Trim();
        var search = (c.In.Search ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        if (search.Length > 0) return await Search(c, search, filter, limit);

        var first = !TryAfter(c.In.After, out var date, out var folder, out var uid);     // a text that is no cursor is the start of the list
        var batch = c.Sql.Batch();
        var rows = batch.Add(ListSql, static r => new MailRow(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8)),
            c.UserId, limit + 1, filter, place, first, first ? DateTimeOffset.UnixEpoch : date, first ? "" : folder, first ? 0L : uid);
        var unread = batch.Add(UnreadSql, static r => r.GetInt32(0), c.UserId, place);
        var synced = batch.Add(SyncedSql, static r => r.GetInt32(0), c.UserId);
        await batch.RunAsync(c.Ct);
        return new MailList(Page<MailRow>.From(rows.Items, limit, CursorOf), synced.Items[0] > 0, place == "starred" ? null : unread.Items[0]);
    }

    /// <summary>The server's search over all mail, as the caller's own mailbox; the filter is applied to what it found. A person without a mailbox finds nothing.</summary>
    private async ValueTask<Result<MailList>> Search(Call<MailQuery> c, string text, string filter, int limit)
    {
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory) return new MailList(new Page<MailRow>([], null), false, null);
        await using var server = await factory.OpenAsync(c.UserId, c.Ct);
        if (server is null) return new MailList(new Page<MailRow>([], null), false, null);
        var found = await server.SearchAsync(text, limit, c.Ct);
        var rows = found
            .Where(h => filter switch { "unread" => !h.Seen, "starred" => h.Starred, "attachments" => h.HasAttachments, _ => true })
            .OrderByDescending(h => h.Date)
            .Take(limit)
            .Select(h => new MailRow(h.FolderId, h.Uid, h.From, h.Subject, h.Date, h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet, h.Seen, h.Starred, h.HasAttachments))
            .ToList();
        return new MailList(new Page<MailRow>(rows, null), true, null);
    }
}
