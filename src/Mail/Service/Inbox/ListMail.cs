using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;

namespace Mail.Inbox;

/// <summary>
/// One page of a person's mail from the cache, newest first, by cursor (LIST-01): the place (role or folder), the filters (states, accounts, days), 50 a page. With a search text it asks the server's own search (Gmail's, over all mail) instead
/// of the cache; that answer is one page without a next one. Only the caller's rows: every statement names the owner (DATA-01, DATA-03), and the search opens the caller's own mailbox. Statements of a place that is no
/// place of the person answer an empty list. The starred place is the starred mail of the inbox and of sent mail (a label would show a mail a second time).
/// </summary>
public sealed class ListMail(IServiceProvider services) : Service<MailQuery, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    // $1 owner, $2 limit + 1, $3 only unread, $4 only starred, $5 only with a file, $6 place, $7 first page, $8..$11 the cursor (date, account, folder, uid), $12 the accounts (null: all),
    // $13 arrived from (null: no limit), $14 arrived before. The order is the index's: arrival (the Date header while it is unknown), account, folder, uid, all newest first.
    public const string ListSql = """
        select h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, coalesce(nullif(a.name, ''), a.address), h.gmail_id, h.row_id, coalesce(h.arrived, h.date)
        from mail_header h
          join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
        where h.owner_id = $1
          and ($12::uuid[] is null or h.account_id = any($12))
          and (($6 = 'starred' and h.starred and s.role in ('inbox', 'sent')) or ($6 <> 'starred' and (s.role = $6 or s.folder_id = $6)))
          and (not $3 or not h.seen) and (not $4 or h.starred) and (not $5 or h.has_attachments)
          and coalesce(h.arrived, h.date) >= coalesce($13::timestamptz, '-infinity'::timestamptz) and coalesce(h.arrived, h.date) < coalesce($14::timestamptz, 'infinity'::timestamptz)
          and ($7 or (coalesce(h.arrived, h.date), h.account_id, h.folder_id, h.uid) < ($8, $9, $10, $11))
        order by coalesce(h.arrived, h.date) desc, h.account_id desc, h.folder_id desc, h.uid desc
        limit $2
        """;

    private const string UnreadSql = "select coalesce(sum(unread), 0)::int from mail_sync where owner_id = $1 and (role = $2 or folder_id = $2) and ($3::uuid[] is null or account_id = any($3))";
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

    // what the caller chose, checked: known states only, a bounded set of accounts, days as given
    private sealed record Choice(bool Unread, bool Starred, bool Attachments, Guid[]? Accounts, SearchDays? Days, DateTimeOffset? Since, DateTimeOffset? Before);

    // a day starts at midnight of the person's time zone (GetUtcOffset, unlike a conversion, has an answer for an hour that a clock change skips)
    private static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    private Choice Chosen(Call<MailQuery> c)
    {
        var states = c.In.States ?? [];
        var accounts = c.In.Accounts is { Count: > 0 } named ? named.Distinct().Take(MailQuery.MaxAccounts).ToArray() : null;
        var (from, to) = (c.In.From, c.In.To);
        var days = from is null && to is null ? null : new SearchDays(from, to);
        var zone = days is null ? TimeZoneInfo.Utc : (services.GetService(typeof(Zones)) as Zones)?.For(c.Caller) ?? TimeZoneInfo.Utc;
        return new Choice(states.Contains(MailQuery.Unread), states.Contains(MailQuery.Starred), states.Contains(MailQuery.Attachments), accounts, days,
            from is { } f ? StartOf(f, zone) : null, to is { } t && t < DateOnly.MaxValue ? StartOf(t.AddDays(1), zone) : null);
    }

    protected override async ValueTask<Result<MailList>> Run(Call<MailQuery> c)
    {
        var limit = Math.Clamp(c.In.Limit, 1, PageRequest.MaxLimit);                       // a limit is never trusted (LIST-01)
        var chosen = Chosen(c);
        var place = string.IsNullOrWhiteSpace(c.In.Place) ? "inbox" : c.In.Place.Trim();
        var search = (c.In.Search ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        if (search.Length > 0) return await Searched(c, search, chosen, limit, place);

        var first = !TryAfter(c.In.After, out var date, out var cursorAccount, out var folder, out var uid);     // a text that is no cursor is the start of the list
        var batch = c.Sql.Batch();
        var rows = batch.Add(ListSql, static r => new MailRow(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8), r.GetGuid(9), r.GetString(10), r.GetString(11), r.GetGuid(12), r.GetFieldValue<DateTimeOffset>(13)),
            c.UserId, limit + 1, chosen.Unread, chosen.Starred, chosen.Attachments, place, first, first ? DateTimeOffset.UnixEpoch : date, first ? Guid.Empty : cursorAccount, first ? "" : folder, first ? 0L : uid,
            chosen.Accounts, chosen.Since, chosen.Before);
        var unread = batch.Add(UnreadSql, static r => r.GetInt32(0), c.UserId, place, chosen.Accounts);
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

    // the search as it is asked, or (Remembered) the person's last answer to the very same question; a list beside a mail is told of a failure instead of breaking
    private async ValueTask<Result<MailList>> Searched(Call<MailQuery> c, string text, Choice chosen, int limit, string place)
    {
        var store = services.GetService(typeof(SearchStore)) as SearchStore;
        var key = string.Join('\u001f', place, text, limit, chosen.Unread, chosen.Starred, chosen.Attachments, string.Join(',', chosen.Accounts ?? []), chosen.Since, chosen.Before);
        if (c.In.Remembered && store?.Get(c.UserId, c.Caller.SessionId, key) is { } kept) return kept;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
        if (c.In.Remembered) limited.CancelAfter((services.GetService(typeof(Mail.Reading.ReadLimits)) as Mail.Reading.ReadLimits ?? Mail.Reading.ReadLimits.Default).Read);
        try
        {
            var found = await Search(c, text, chosen, limit, limited.Token);
            store?.Put(c.UserId, c.Caller.SessionId, key, found);
            return found;
        }
        catch (Exception e) when (c.In.Remembered && !c.Ct.IsCancellationRequested)
        {
            // the code only, never the words of a mail server
            (services.GetService(typeof(ILogger<ListMail>)) as ILogger<ListMail>)?.LogWarning("The search for the list beside a mail failed: {Code}", e is MailServerException m ? m.Code : e.GetType().Name);
            return new Error(ErrorKind.BadGateway, "mail.server_failed", "The mailbox did not answer.");
        }
    }

    /// <summary>
    /// The server's search over all mail of every account of the person (or those chosen): each account's Gmail search is asked, within the days chosen, the hits are merged by date; the states are applied to what they found.
    /// A person without an account finds nothing. Only the caller's accounts are opened (the store names the owner).
    /// </summary>
    private async ValueTask<MailList> Search(Call<MailQuery> c, string text, Choice chosen, int limit, CancellationToken ct)
    {
        var empty = new MailList(new Page<MailRow>([], null), false, null);
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory || services.GetService(typeof(AccountStore)) is not AccountStore store) return empty;
        var all = await store.ListAsync(c.UserId, ct);
        if (all.Count == 0) return empty;
        var rows = new List<MailRow>();
        foreach (var account in all.Where(a => chosen.Accounts is null || chosen.Accounts.Contains(a.Id)))
        {
            await using var server = await factory.OpenAsync(c.UserId, account.Id, ct);
            if (server is null) continue;
            var hits = await server.SearchAsync(text, limit, ct, chosen.Days);
            var ids = await RowIdsAsync(c, account.Id, hits);
            foreach (var h in hits)
                rows.Add(new MailRow(h.FolderId, h.Uid, h.From, h.Subject, h.Date, h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet, h.Seen, h.Starred, h.HasAttachments, account.Id, account.Label, h.GmailId, ids.GetValueOrDefault(h.GmailId), h.Arrived));
        }
        var found = rows
            .Where(r => (!chosen.Unread || !r.Seen) && (!chosen.Starred || r.Starred) && (!chosen.Attachments || r.HasAttachments))
            .Where(r => (chosen.Since is not { } since || (r.Arrived ?? r.Date) >= since) && (chosen.Before is not { } before || (r.Arrived ?? r.Date) < before))
            .OrderByDescending(r => r.Arrived ?? r.Date).Take(limit).ToList();
        return new MailList(new Page<MailRow>(found, null), true, null, [.. all.Select(a => new AccountChip(a.Id, a.Label))]);
    }
}
