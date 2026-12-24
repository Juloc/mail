using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;

namespace Mail.Inbox;

/// <summary>
/// One page of a person's mail from the cache, newest first, by cursor (LIST-01) or by page number with the total (the lists a person reads): the place (role or folder), the filters (states, accounts, days), 50 a page. With a search text it asks the server's own search (Gmail's, over all mail) instead
/// of the cache; that answer is one page without a next one. Only the caller's rows: every statement names the owner (DATA-01, DATA-03), and the search opens the caller's own mailbox. Statements of a place that is no
/// place of the person answer an empty list. The starred place is the starred mail of the inbox and of sent mail (a label would show a mail a second time).
/// </summary>
public sealed partial class ListMail(IServiceProvider services) : Service<MailQuery, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    // $1 owner, $2 limit + 1, $3 only unread, $4 only starred, $5 only with a file, $6 place, $7 first page, $8..$11 the cursor (date, account, folder, uid), $12 the accounts (null: all),
    // $13 arrived from (null: no limit), $14 arrived before, $15 the cursor's word (only a list sorted by a text). The words of the statements below are fixed: a request picks one of them, it never writes SQL.
    private const string ListColumns = "select h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, coalesce(nullif(a.name, ''), a.address), h.gmail_id, h.row_id, coalesce(h.arrived, h.date), coalesce(h.to_text, '')";
    private const string ListFrom = """

        from mail_header h
          join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
        where h.owner_id = $1
          and ($12::uuid[] is null or h.account_id = any($12))
          and (($6 = 'starred' and h.starred and s.role in ('inbox', 'sent')) or ($6 <> 'starred' and (s.role = $6 or s.folder_id = $6 or '/' || s.folder_id = $6)))
          and (not $3 or not h.seen) and (not $4 or h.starred) and (not $5 or h.has_attachments)
          and coalesce(h.arrived, h.date) >= coalesce($13::timestamptz, '-infinity'::timestamptz) and coalesce(h.arrived, h.date) < coalesce($14::timestamptz, 'infinity'::timestamptz)
        """;

    private const string Newest = "coalesce(h.arrived, h.date) desc, h.account_id desc, h.folder_id desc, h.uid desc";
    private const string Older = "(coalesce(h.arrived, h.date), h.account_id, h.folder_id, h.uid) < ($8, $9, $10, $11)";

    // the word a text order goes by: the cut and the lower case are the database's, so the order, the cursor and the comparison can never differ
    private static string Word(string sort) => "left(lower(translate(" + sort switch
    {
        MailSort.From => Name("h.from_text"),
        MailSort.Subject => "h.subject",
        MailSort.Recipient => Name("split_part(coalesce(h.to_text, ''), chr(10), 1)"),
        _ => "coalesce(nullif(a.name, ''), a.address)",
    } + ", chr(31), ' ')), " + MailSort.KeyLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";

    // a person as a row writes them: the name, else the address (SenderName)
    private static string Name(string line) => "case when position('<' in " + line + ") = 0 then trim(both ' \"' from " + line + ") else coalesce(nullif(trim(both ' \"' from split_part(" + line + ", '<', 1)), ''), trim(both ' <>' from " + line + ")) end";

    private static readonly Dictionary<(string Sort, bool Ascending), string> Statements = MailSort.All.Append(MailSort.Recipient)
        .SelectMany(sort => new[] { false, true }, (sort, ascending) => (sort, ascending)).ToDictionary(k => k, k => Statement(k.sort, k.ascending));

    private static string Statement(string sort, bool ascending)
    {
        if (sort == MailSort.Date)
        {
            var after = ascending ? "(coalesce(h.arrived, h.date), h.account_id, h.folder_id, h.uid) > ($8, $9, $10, $11)" : Older;
            return ListColumns + ", ''" + ListFrom + "\n  and ($7 or " + after + ")\norder by " + OrderBy(sort, ascending) + "\nlimit $2";
        }
        var word = Word(sort);
        return ListColumns + ", " + word + ListFrom + "\n  and ($7 or " + word + (ascending ? " > " : " < ") + "$15 or (" + word + " = $15 and " + Older + "))\norder by " + OrderBy(sort, ascending) + "\nlimit $2";
    }

    // the numbered page: the same rows and filters, counted or numbered. The words keep only the parameters they name, so they are numbered anew:
    // $1 owner, $2 only unread, $3 only starred, $4 only with a file, $5 place, $6 the accounts, $7 arrived from, $8 arrived before
    private static readonly string CountFrom = System.Text.RegularExpressions.Regex.Replace(ListFrom, @"\$(\d+)", static m => m.Value switch
    {
        "$3" => "$2", "$4" => "$3", "$5" => "$4", "$6" => "$5", "$12" => "$6", "$13" => "$7", "$14" => "$8", var same => same,
    });

    // a numbered page in two steps: the order runs over the keys alone, then only the rows of the page are read whole (with 38,563 mails a late page of a text order took 440 ms otherwise)
    private static string NumberedRows(string sort, bool ascending, string keys, int size, int offset) =>
        ListColumns + ", " + (sort == MailSort.Date ? "''" : Word(sort)) + " from (select h.row_id as id" + keys + " order by " + OrderBy(sort, ascending) + " limit $" + size + " offset $" + offset + """
            ) p
              join mail_header h on h.owner_id = $1 and h.row_id = p.id
              join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
            order by 
            """ + OrderBy(sort, ascending);

    // conversations: the place alone picks the mails that are grouped, the filters only say whether a group stays (one of its mails meets all of them at once)
    private static readonly int FiltersAt = CountFrom.IndexOf("and (not $2 or not h.seen)", StringComparison.Ordinal);
    private static readonly string GroupPlace = CountFrom[..FiltersAt], GroupFilters = CountFrom[(FiltersAt + "and ".Length)..];
    private const string ByNewest = "order by coalesce(h.arrived, h.date) desc, h.uid desc";

    // one row per conversation of the place. $9 and $10 (only with an opened mail) name it: it marks its conversation and keeps it in a list of unread mails
    private static string Grouped(List<object?> values, OpenMail? open, Choice chosen)
    {
        var (filters, opened) = (GroupFilters, "false");
        if (open is not null)
        {
            values.Add(open.Account);
            values.Add(open.Id);
            var it = "h.account_id = $" + (values.Count - 1) + " and h.gmail_id = $" + values.Count;
            opened = "bool_or(" + it + ")";
            if (chosen.Unread) filters = filters.Replace("or not h.seen)", "or not h.seen or (" + it + "))", StringComparison.Ordinal);
        }
        return "select h.account_id, h.folder_id, max(coalesce(h.arrived, h.date)) as at, (array_agg(h.row_id " + ByNewest + "))[1] as id, (array_agg(h.uid " + ByNewest + "))[1] as uid, "
            + "bool_or(not h.seen) as unread, bool_or(h.starred) as star, bool_or(h.has_attachments) as clip, " + opened + " as opened"
            + GroupPlace + "\ngroup by h.account_id, h.folder_id, h.thread_id, case when h.thread_id = '' then h.row_id end\nhaving bool_or(" + filters + ")";
    }

    // the order by date is the group's own; a text order goes by the newest mail's words
    private static string GroupSource(string grouped, string sort) => "(" + grouped + ") g" + (sort == MailSort.Date ? ""
        : " join mail_header h on h.owner_id = $1 and h.row_id = g.id join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id");

    private static string GroupOrder(string sort, bool ascending) => sort != MailSort.Date ? OrderBy(sort, ascending)
        : ascending ? "g.at, g.account_id, g.folder_id, g.uid" : "g.at desc, g.account_id desc, g.folder_id desc, g.uid desc";

    // the mails of a row's conversation in its account: each once however many folders hold it, without trash and spam (a row in one of those: the mails of its own folder)
    private const string ConversationCount = """
        case when h.thread_id = '' then 1 else (
          select count(distinct case when c.gmail_id = '' then c.row_id::text else c.gmail_id end)::int
          from mail_header c join mail_sync cs on cs.account_id = c.account_id and cs.folder_id = c.folder_id and cs.owner_id = c.owner_id
          where c.owner_id = $1 and c.account_id = h.account_id and c.thread_id = h.thread_id and c.thread_id <> ''
            and case when exists (select 1 from mail_sync o where o.owner_id = $1 and o.account_id = h.account_id and o.folder_id = h.folder_id and o.role in ('trash', 'junk')) then c.folder_id = h.folder_id else cs.role not in ('trash', 'junk') end) end
        """;

    // the rows of one page of conversations: keys first, then only the page's rows are read whole and counted
    private static string GroupedRows(string sort, bool ascending, string grouped, int size, int offset) =>
        ListColumns.Replace("h.seen, h.starred, h.has_attachments", "not p.unread, p.star, p.clip", StringComparison.Ordinal) + ", " + (sort == MailSort.Date ? "''" : Word(sort)) + ", " + ConversationCount + ", p.opened"
        + " from (select g.id, g.unread, g.star, g.clip, g.opened from " + GroupSource(grouped, sort) + " order by " + GroupOrder(sort, ascending) + " limit $" + size + " offset $" + offset + """
            ) p
              join mail_header h on h.owner_id = $1 and h.row_id = p.id
              join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
            order by 
            """ + OrderBy(sort, ascending);

    private static string OrderBy(string sort, bool ascending) => sort == MailSort.Date
        ? ascending ? "coalesce(h.arrived, h.date), h.account_id, h.folder_id, h.uid" : Newest
        : Word(sort) + (ascending ? " asc, " : " desc, ") + Newest;

    // the opened mail stays in a list of unread mails: opening it has just marked it read
    private static string Keeping(string statement, List<object?> values, OpenMail? open, Choice chosen)
    {
        if (open is null || !chosen.Unread) return statement;
        values.Add(open.Account);
        values.Add(open.Id);
        return statement.Replace("or not h.seen)", "or not h.seen or (h.account_id = $" + (values.Count - 1) + " and h.gmail_id = $" + values.Count + "))", StringComparison.Ordinal);
    }

    /// <summary>The statement of the list for an order (a speed test reads the database's plan of it).</summary>
    public static string Sql(string sort, bool ascending) => Statements[(sort, ascending)];

    /// <summary>The list as it is without a word about its order: newest first.</summary>
    public static string ListSql => Sql(MailSort.Date, false);

    // the unread conversations (drafts: mails), counted in the copy, so the number is the list's own; a folder not copied to its end says the server's number
    private const string UnreadSql = """
        select coalesce(sum(case when s.complete then (select count(distinct case when h.thread_id = '' or s.role = 'drafts' then h.row_id::text else h.thread_id end) from mail_header h where h.owner_id = $1 and h.account_id = s.account_id and h.folder_id = s.folder_id and not h.seen) else s.unread end), 0)::int
        from mail_sync s where s.owner_id = $1 and (s.role = $2 or s.folder_id = $2 or '/' || s.folder_id = $2) and ($3::uuid[] is null or s.account_id = any($3))
        """;
    // the person's arrangement of the reading pane (Arrangement), read in the list's own trip so no page asks for it again
    private const string PaneSql = "select value #>> '{}' from user_settings where user_id = $1 and key = 'mail.pane'";
    private const string SyncedSql = "select count(*)::int from mail_sync where owner_id = $1";
    private const string AccountsSql = "select id, coalesce(nullif(name, ''), address) from mail_account where owner_id = $1 order by lower(name), lower(address), id";

    // the order, then the word (empty for the date), then the arrival and the key of the mail
    private static string Order(string sort, bool ascending) => sort + (ascending ? "+" : "-");

    private static string CursorOf(string order, MailRow r) => Cursor.Encode(order, r.SortText, (r.Arrived ?? r.Date).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        r.AccountId.ToString("D"), r.FolderId, r.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // a cursor of another order is no cursor: the list starts at its top
    private static bool TryAfter(string? after, string order, out string word, out DateTimeOffset date, out Guid account, out string folder, out long uid)
    {
        (word, date, account, folder, uid) = ("", default, default, "", 0);
        if (!Cursor.TryDecode(after, 6, out var p) || p[0] != order) return false;
        (word, folder) = (p[1], p[4]);
        return DateTimeOffset.TryParse(p[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out date)
            && Guid.TryParse(p[3], out account)
            && long.TryParse(p[5], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid);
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
        var sort = MailSort.All.Contains(c.In.Sort) ? c.In.Sort : MailSort.Date;
        if (search.Length > 0)
        {
            var searched = await Searched(c, search, chosen, limit, place, sort == MailSort.From && place is "sent" or "drafts" ? MailSort.Recipient : sort);
            if (!searched.Ok) return searched;
            var chosenPane = await c.Sql.QueryAsync(PaneSql, static r => r.GetString(0), c.Ct, c.UserId);
            return searched.Value with { Pane = Arrangement.Of(chosenPane.Count > 0 ? chosenPane[0] : null) };
        }

        if (sort == MailSort.From && place is "sent" or "drafts") sort = MailSort.Recipient;          // those lists show whom the mail went to
        var order = Order(sort, c.In.Ascending);
        var numbered = c.In.Page > 0;
        var (word, date, cursorAccount, folder, uid) = ("", default(DateTimeOffset), Guid.Empty, "", 0L);
        var first = !TryAfter(c.In.After, order, out word, out date, out cursorAccount, out folder, out uid);     // a text that is no cursor is the start of the list

        List<object?> Filtered() => [c.UserId, chosen.Unread, chosen.Starred, chosen.Attachments, place, chosen.Accounts, chosen.Since, chosen.Before];
        var threads = c.In.Threads && numbered && place is not ("drafts" or "starred");          // those are about single mails

        // the rows of one numbered page, or of the list from a cursor
        (string Sql, object?[] Values) Rows(int page)
        {
            if (threads)
            {
                var groupValues = Filtered();
                var grouped = Grouped(groupValues, c.In.Open, chosen);
                groupValues.Add(limit);
                groupValues.Add((page - 1L) * limit);
                return (GroupedRows(sort, c.In.Ascending, grouped, groupValues.Count - 1, groupValues.Count), [.. groupValues]);
            }
            if (numbered)
            {
                var chosenValues = Filtered();
                var keys = Keeping(CountFrom, chosenValues, c.In.Open, chosen);
                chosenValues.Add(limit);
                chosenValues.Add((page - 1L) * limit);
                return (NumberedRows(sort, c.In.Ascending, keys, chosenValues.Count - 1, chosenValues.Count), [.. chosenValues]);
            }
            List<object?> values = [c.UserId, limit + 1, chosen.Unread, chosen.Starred, chosen.Attachments, place, first, first ? DateTimeOffset.UnixEpoch : date, first ? Guid.Empty : cursorAccount, first ? "" : folder, first ? 0L : uid,
                chosen.Accounts, chosen.Since, chosen.Before];
            if (sort != MailSort.Date) values.Add(first ? "" : word);
            return (Sql(sort, c.In.Ascending), [.. values]);
        }
        MailRow Read(Npgsql.NpgsqlDataReader r) => threads
            ? Held(r) with { SortText = r.GetString(15), Count = r.GetInt32(16), HoldsOpen = r.GetBoolean(17) }
            : Held(r) with { SortText = r.GetString(15) };

        var batch = c.Sql.Batch();
        var statement = Rows(Math.Max(1, c.In.Page));
        var rows = batch.Add(statement.Sql, Read, statement.Values);
        Func<long>? total = null;
        if (numbered)
        {
            var values = Filtered();
            var counting = threads ? "select count(*) from (" + Grouped(values, c.In.Open, chosen) + ") g" : Keeping("select count(*)" + CountFrom, values, c.In.Open, chosen);
            var counted = batch.Add(counting, static r => r.GetInt64(0), [.. values]);
            total = () => counted.Items[0];
        }
        var unread = batch.Add(UnreadSql, static r => r.GetInt32(0), c.UserId, place, chosen.Accounts);
        var synced = batch.Add(SyncedSql, static r => r.GetInt32(0), c.UserId);
        var accounts = batch.Add(AccountsSql, static r => new AccountChip(r.GetGuid(0), r.GetString(1)), c.UserId);
        var boxes = batch.Add(BoxMenu.Sql, BoxMenu.Read, c.UserId);          // the menu beside the list, in the same trip
        var pane = batch.Add(PaneSql, static r => r.GetString(0), c.UserId);
        await batch.RunAsync(c.Ct);
        BoxMenu.Set(c.UserId, boxes.Items);
        // beside the page, never waited for: a connection is made ready and the newest inbox mails are read into memory, so opening one is quick
        (services.GetService(typeof(Mail.Reading.MailWarmup)) as Mail.Reading.MailWarmup)?.Start(c.UserId, accounts.Items.Select(a => a.Id));

        var found = rows.Items;
        var number = 1;
        var count = total?.Invoke() ?? 0;
        if (numbered)
        {
            var pages = (int)Math.Clamp((count + limit - 1) / limit, 1, int.MaxValue);
            number = Math.Min(c.In.Page, pages);
            var again = found.Count == 0 && number != c.In.Page && count > 0;          // behind the end: the last page, in one more trip
            if (c.In.Open is { Locate: true } open && count > 0 && !found.Any(r => threads ? r.HoldsOpen : r.AccountId == open.Account && r.GmailId == open.Id))
            {
                var values = Filtered();
                string locating;
                if (threads)
                {
                    var grouped = Grouped(values, open, chosen);
                    locating = "select x.n from (select row_number() over (order by " + GroupOrder(sort, c.In.Ascending) + ") as n, g.opened from " + GroupSource(grouped, sort) + ") x where x.opened order by x.n limit 1";
                }
                else
                {
                    var kept = Keeping("select x.n from (select row_number() over (order by " + OrderBy(sort, c.In.Ascending) + ") as n, h.account_id as a, h.gmail_id as g" + CountFrom, values, open, chosen);
                    values.Add(open.Account);
                    values.Add(open.Id);
                    locating = kept + ") x where x.a = $" + (values.Count - 1) + " and x.g = $" + values.Count + " order by x.n limit 1";
                }
                var at = await c.Sql.QueryAsync(locating, static r => r.GetInt64(0), c.Ct, [.. values]);
                if (at is [var n])
                {
                    var its = (int)((n - 1) / limit) + 1;
                    again |= its != number;
                    number = its;
                }
            }
            if (again)
            {
                var other = Rows(number);
                found = await c.Sql.QueryAsync(other.Sql, Read, c.Ct, other.Values);
            }
        }
        var answer = numbered ? new Page<MailRow>(found, null) : Page<MailRow>.From(found, limit, r => CursorOf(order, r));
        return new MailList(answer, synced.Items[0] > 0, place == "starred" ? null : unread.Items[0], accounts.Items, Total: count, Number: number, Pane: Arrangement.Of(pane.Items.Count > 0 ? pane.Items[0] : null));
    }

    private static MailRow Held(Npgsql.NpgsqlDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8),
        r.GetGuid(9), r.GetString(10), r.GetString(11), r.GetGuid(12), r.GetFieldValue<DateTimeOffset>(13), To: r.GetString(14));

}
