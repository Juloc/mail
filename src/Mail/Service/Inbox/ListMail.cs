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

    // $1 owner, $2 limit + 1, $3 filter, $4 place, $5 first page, $6..$9 the cursor (date, account, folder, uid), $10 the account filter (null: all). The order is the index's: arrival (the Date header while it is unknown), account, folder, uid, all newest first.
    private const string ListSql = """
        select h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, coalesce(nullif(a.name, ''), a.address), h.gmail_id, h.row_id, coalesce(h.arrived, h.date)
        from mail_header h
          join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
        where h.owner_id = $1
          and ($10::uuid is null or h.account_id = $10)
          and (($4 = 'starred' and h.starred and s.role in ('inbox', 'sent')) or ($4 <> 'starred' and (s.role = $4 or s.folder_id = $4)))
          and ($3 = 'all' or ($3 = 'unread' and not h.seen) or ($3 = 'starred' and h.starred) or ($3 = 'attachments' and h.has_attachments))
          and ($5 or (coalesce(h.arrived, h.date), h.account_id, h.folder_id, h.uid) < ($6, $7, $8, $9))
        order by coalesce(h.arrived, h.date) desc, h.account_id desc, h.folder_id desc, h.uid desc
        limit $2
        """;

    private const string UnreadSql = "select coalesce(sum(unread), 0)::int from mail_sync where owner_id = $1 and (role = $2 or folder_id = $2) and ($3::uuid is null or account_id = $3)";
    private const string SyncedSql = "select count(*)::int from mail_sync where owner_id = $1";
    private const string AccountsSql = "select id, coalesce(nullif(name, ''), address) from mail_account where owner_id = $1 order by lower(name), lower(address), id";

    private static string CursorOf(MailRow r) => Cursor.Encode((r.Arrived ?? r.Date).ToString("O", System.Globalization.CultureInfo.InvariantCulture), r.AccountId.ToString("D"), r.FolderId, r.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static bool TryAfter(string? after, out DateTimeOffset date, out Guid account, out string folder, out long uid)
    {
        (date, account, folder, uid) = (default, default, "", 0);
        return Cursor.TryDecode(after, 4, out var p)
            && DateTimeOffset.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out date)
            && Guid.TryParse(p[1], out account)
            && long.TryParse(p[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid) && ((folder = p[2]) is not null);
    }

    protected override async ValueTask<Result<MailList>> Run(Call<MailQuery> c)
    {
        var limit = Math.Clamp(c.In.Limit, 1, PageRequest.MaxLimit);                       // a limit is never trusted (LIST-01)
        var filter = MailQuery.Filters.Contains(c.In.Filter) ? c.In.Filter! : "all";
        var place = string.IsNullOrWhiteSpace(c.In.Place) ? "inbox" : c.In.Place.Trim();
        var search = (c.In.Search ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        if (search.Length > 0) return await Search(c, search, filter, limit);

        var first = !TryAfter(c.In.After, out var date, out var cursorAccount, out var folder, out var uid);     // a text that is no cursor is the start of the list
        var batch = c.Sql.Batch();
        var rows = batch.Add(ListSql, static r => new MailRow(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), r.GetGuid(9), r.GetString(10), r.GetString(11), r.GetGuid(12), r.GetFieldValue<DateTimeOffset>(13)),
            c.UserId, limit + 1, filter, place, first, first ? DateTimeOffset.UnixEpoch : date, first ? Guid.Empty : cursorAccount, first ? "" : folder, first ? 0L : uid, c.In.Account);
        var unread = batch.Add(UnreadSql, static r => r.GetInt32(0), c.UserId, place, c.In.Account);
        var synced = batch.Add(SyncedSql, static r => r.GetInt32(0), c.UserId);
        var accounts = batch.Add(AccountsSql, static r => new AccountChip(r.GetGuid(0), r.GetString(1)), c.UserId);
        await batch.RunAsync(c.Ct);
        return new MailList(Page<MailRow>.From(rows.Items, limit, CursorOf), synced.Items[0] > 0, place == "starred" ? null : unread.Items[0], accounts.Items);
    }

    // the row of the cache that stands for a hit, by its Gmail id, so it can be chosen (F2): the copy in the place shown, else the one in the inbox, else any. A hit the cache does not hold has no row and cannot be chosen.
    // $1 owner, $2 account, $3 ids, $4 place
    private const string RowIdsSql = """
        select distinct on (h.gmail_id) h.gmail_id, h.row_id
        from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = any($3)
        order by h.gmail_id, (s.role = $4 or h.folder_id = $4) desc, (s.role = 'inbox') desc, h.folder_id
        """;

    private static async ValueTask<Dictionary<string, Guid>> RowIdsAsync(Call<MailQuery> c, Guid account, IReadOnlyList<MailHeader> hits)
    {
        var wanted = hits.Select(h => h.GmailId).Where(i => i.Length > 0).Distinct().ToArray();
        if (wanted.Length == 0) return [];
        var place = string.IsNullOrWhiteSpace(c.In.Place) ? "inbox" : c.In.Place.Trim();
        var found = await c.Sql.QueryAsync(RowIdsSql, static r => (GmailId: r.GetString(0), Row: r.GetGuid(1)), c.Ct, c.UserId, account, wanted, place);
        return found.ToDictionary(x => x.GmailId, x => x.Row, StringComparer.Ordinal);
    }

    /// <summary>
    /// The server's search over all mail of every account of the person (or the one chosen): each account's Gmail search is asked, the hits are merged by date; the filter is applied to what they found.
    /// A person without an account finds nothing. Only the caller's accounts are opened (the store names the owner).
    /// </summary>
    private async ValueTask<Result<MailList>> Search(Call<MailQuery> c, string text, string filter, int limit)
    {
        var empty = new MailList(new Page<MailRow>([], null), false, null);
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory || services.GetService(typeof(AccountStore)) is not AccountStore store) return empty;
        var all = await store.ListAsync(c.UserId, c.Ct);
        var accounts = all.Where(a => c.In.Account is null || a.Id == c.In.Account).ToList();
        if (accounts.Count == 0) return empty;
        var rows = new List<MailRow>();
        foreach (var account in accounts)
        {
            await using var server = await factory.OpenAsync(c.UserId, account.Id, c.Ct);
            if (server is null) continue;
            var hits = await server.SearchAsync(text, limit, c.Ct);
            var ids = await RowIdsAsync(c, account.Id, hits);
            foreach (var h in hits)
                rows.Add(new MailRow(h.FolderId, h.Uid, h.From, h.Subject, h.Date, h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet, h.Seen, h.Starred, h.HasAttachments, account.Id, account.Label, h.GmailId, ids.GetValueOrDefault(h.GmailId), h.Arrived));
        }
        var found = rows
            .Where(r => filter switch { "unread" => !r.Seen, "starred" => r.Starred, "attachments" => r.HasAttachments, _ => true })
            .OrderByDescending(r => r.Arrived ?? r.Date).Take(limit).ToList();
        return new MailList(new Page<MailRow>(found, null), true, null, [.. all.Select(a => new AccountChip(a.Id, a.Label))]);
    }
}
