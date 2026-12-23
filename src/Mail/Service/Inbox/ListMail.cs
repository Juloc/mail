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
public sealed class ListMail(IServiceProvider services) : Service<MailQuery, MailList>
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

    // counted in the copy, so the number is the list's own; a folder not copied to its end says the server's number
    private const string UnreadSql = """
        select coalesce(sum(case when s.complete then (select count(*) from mail_header h where h.owner_id = $1 and h.account_id = s.account_id and h.folder_id = s.folder_id and not h.seen) else s.unread end), 0)::int
        from mail_sync s where s.owner_id = $1 and (s.role = $2 or s.folder_id = $2 or '/' || s.folder_id = $2) and ($3::uuid[] is null or s.account_id = any($3))
        """;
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
        if (search.Length > 0) return await Searched(c, search, chosen, limit, place, sort == MailSort.From && place is "sent" or "drafts" ? MailSort.Recipient : sort, c.In.Ascending);

        if (sort == MailSort.From && place is "sent" or "drafts") sort = MailSort.Recipient;          // those lists show whom the mail went to
        var order = Order(sort, c.In.Ascending);
        var numbered = c.In.Page > 0;
        var (word, date, cursorAccount, folder, uid) = ("", default(DateTimeOffset), Guid.Empty, "", 0L);
        var first = !TryAfter(c.In.After, order, out word, out date, out cursorAccount, out folder, out uid);     // a text that is no cursor is the start of the list

        List<object?> Filtered() => [c.UserId, chosen.Unread, chosen.Starred, chosen.Attachments, place, chosen.Accounts, chosen.Since, chosen.Before];

        // the rows of one numbered page, or of the list from a cursor
        (string Sql, object?[] Values) Rows(int page)
        {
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
        static MailRow Read(Npgsql.NpgsqlDataReader r) => Held(r) with { SortText = r.GetString(15) };

        var batch = c.Sql.Batch();
        var statement = Rows(Math.Max(1, c.In.Page));
        var rows = batch.Add(statement.Sql, Read, statement.Values);
        Func<long>? total = null;
        if (numbered)
        {
            var values = Filtered();
            var counted = batch.Add(Keeping("select count(*)" + CountFrom, values, c.In.Open, chosen), static r => r.GetInt64(0), [.. values]);
            total = () => counted.Items[0];
        }
        var unread = batch.Add(UnreadSql, static r => r.GetInt32(0), c.UserId, place, chosen.Accounts);
        var synced = batch.Add(SyncedSql, static r => r.GetInt32(0), c.UserId);
        var accounts = batch.Add(AccountsSql, static r => new AccountChip(r.GetGuid(0), r.GetString(1)), c.UserId);
        var boxes = batch.Add(BoxMenu.Sql, BoxMenu.Read, c.UserId);          // the menu beside the list, in the same trip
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
            if (c.In.Open is { Locate: true } open && count > 0 && !found.Any(r => r.AccountId == open.Account && r.GmailId == open.Id))
            {
                var values = Filtered();
                var kept = Keeping("select x.n from (select row_number() over (order by " + OrderBy(sort, c.In.Ascending) + ") as n, h.account_id as a, h.gmail_id as g" + CountFrom, values, open, chosen);
                values.Add(open.Account);
                values.Add(open.Id);
                var at = await c.Sql.QueryAsync(kept + ") x where x.a = $" + (values.Count - 1) + " and x.g = $" + values.Count + " order by x.n limit 1", static r => r.GetInt64(0), c.Ct, [.. values]);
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
        return new MailList(answer, synced.Items[0] > 0, place == "starred" ? null : unread.Items[0], accounts.Items, Total: count, Number: number);
    }

    // the rows of Mail's copy for hits of Gmail, by their ids: the copy in the place shown, else the one in the inbox, else any. A hit held this way is not fetched again.
    // $1 owner, $2 account, $3 ids, $4 place
    private const string KnownSql = """
        select distinct on (h.gmail_id) h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, '', h.gmail_id, h.row_id, coalesce(h.arrived, h.date), coalesce(h.to_text, '')
        from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = any($3)
        order by h.gmail_id, (s.role = $4 or h.folder_id = $4 or '/' || h.folder_id = $4) desc, (s.role = 'inbox') desc, h.folder_id
        """;

    // Mail's own copy: sender, subject and first words; every word must be in one of them. $1 owner, $2 accounts, $3 words as patterns, $4 unread, $5 starred, $6 with a file, $7 since, $8 before, $9 how many
    private const string CopySql = """
        select * from (
          select distinct on (h.account_id, coalesce(nullif(h.gmail_id, ''), h.row_id::text)) h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, '' as name, h.gmail_id, h.row_id, coalesce(h.arrived, h.date) as arrived, coalesce(h.to_text, '') as to_text
          from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
          where h.owner_id = $1 and h.account_id = any($2) and s.role not in ('trash', 'junk')
            and not exists (select 1 from unnest($3::text[]) w where not (h.from_text ilike w or h.subject ilike w or h.snippet ilike w))
            and (not $4 or not h.seen) and (not $5 or h.starred) and (not $6 or h.has_attachments)
            and coalesce(h.arrived, h.date) >= coalesce($7::timestamptz, '-infinity'::timestamptz) and coalesce(h.arrived, h.date) < coalesce($8::timestamptz, 'infinity'::timestamptz)
          order by h.account_id, coalesce(nullif(h.gmail_id, ''), h.row_id::text), (s.role = 'inbox') desc, h.folder_id
        ) one
        order by arrived desc limit $9
        """;

    // the answer of a search is one page: the person's order is laid over it here, by the same words the cache sorts by
    private static List<MailRow> Sorted(IReadOnlyList<MailRow> newestFirst, string sort, bool ascending)
    {
        var rows = newestFirst.ToList();
        if (sort == MailSort.Date) { if (ascending) rows.Reverse(); return rows; }
        // the app runs without the system's language tables, so an umlaut is put beside its letter here, as the database does for the cache
        string Key(MailRow r) => (sort == MailSort.From ? Mail.Places.SenderName.Of(r.From) : sort == MailSort.Recipient ? Mail.Places.SenderName.Of(Mail.Places.SenderName.Lines(r.To).FirstOrDefault()) : sort == MailSort.Subject ? r.Subject : r.AccountName).ToLowerInvariant()
            .Replace('ä', 'a').Replace('ö', 'o').Replace('ü', 'u').Replace("ß", "ss");
        var comparer = StringComparer.Ordinal;
        return [.. ascending ? rows.OrderBy(Key, comparer) : rows.OrderByDescending(Key, comparer)];          // a stable sort: the same word stays newest first
    }

    private static readonly TimeSpan LongestSearch = TimeSpan.FromSeconds(8);

    private static MailRow Held(Npgsql.NpgsqlDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5), r.GetBoolean(6), r.GetBoolean(7), r.GetBoolean(8),
        r.GetGuid(9), r.GetString(10), r.GetString(11), r.GetGuid(12), r.GetFieldValue<DateTimeOffset>(13), To: r.GetString(14));

    /// <summary>The person's words as patterns that match themselves only: no wildcard of theirs, no regular expression.</summary>
    private static string[] Patterns(string text) =>
        [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('"')).Where(w => w.Length > 0).Select(w => "%" + w.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")];

    // one account: Gmail's hits, from Mail's copy where it holds them, and the heads of the others
    private static async Task<(List<MailRow> Rows, int Questions)> AskAsync(MailSessions sessions, Npgsql.NpgsqlDataSource db, Guid owner, MailAccount account, string text, int limit, SearchFilter filter, string place, CancellationToken ct)
    {
        await using var server = await sessions.OpenAsync(owner, account.Id, ct) ?? throw new MailServerException("mail.not_connected", "No mailbox is connected.");
        var hits = await server.SearchHitsAsync(text, limit, filter, ct);
        var ids = hits.Select(h => h.GmailId).Where(i => i.Length > 0).Distinct().ToArray();
        var known = ids.Length == 0 ? [] : (await db.QueryAsync(KnownSql, Held, ct, owner, account.Id, ids, place)).ToDictionary(r => r.GmailId, StringComparer.Ordinal);
        var rows = new List<MailRow>(hits.Count);
        foreach (var group in hits.Where(h => !known.ContainsKey(h.GmailId)).GroupBy(h => h.FolderId))
            foreach (var h in await server.HeadersOfAsync(group.Key, [.. group.Select(x => x.Uid).Order()], ct))
                rows.Add(new MailRow(h.FolderId, h.Uid, h.From, h.Subject, h.Date, h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet, h.Seen, h.Starred, h.HasAttachments, account.Id, account.Label, h.GmailId, Arrived: h.Arrived, To: h.To));
        rows.AddRange(hits.Where(h => known.ContainsKey(h.GmailId)).Select(h => known[h.GmailId] with { AccountName = account.Label }));
        return (rows, (server as ICountsQuestions)?.Questions ?? 0);
    }

    // the search as it is asked, or (Remembered) the person's last answer to the very same question; a list beside a mail is told of a failure instead of breaking
    private async ValueTask<Result<MailList>> Searched(Call<MailQuery> c, string text, Choice chosen, int limit, string place, string sort, bool ascending)
    {
        var store = services.GetService(typeof(SearchStore)) as SearchStore;
        var key = string.Join('\u001f', place, text, limit, chosen.Unread, chosen.Starred, chosen.Attachments, string.Join(',', chosen.Accounts ?? []), chosen.Since, chosen.Before, sort, ascending);
        if (c.In.Remembered && store?.Get(c.UserId, c.Caller.SessionId, key) is { } kept) return kept;
        try
        {
            var found = await Search(c, text, chosen, limit, place, c.Ct);
            found = found with { Items = new Page<MailRow>(Sorted(found.Items.Items, sort, ascending), null) };
            // beside a mail a list with a hole in it is not shown: the mail stands alone, and the next click asks again
            if (c.In.Remembered && found.Missing is not null) return new Error(ErrorKind.BadGateway, "mail.server_failed", "The mailbox did not answer.");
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
    /// Mail's own copy and Gmail's search over all mail of the chosen accounts, all at the same time on ready connections; the filters go into Gmail's question, so 50 hits are 50 hits. After the wait the page answers with
    /// what is there and names the accounts whose Gmail has not answered (<see cref="MailList.Missing"/>). A person without an account finds nothing. Only the caller's accounts are asked (the store names the owner).
    /// </summary>
    private async ValueTask<MailList> Search(Call<MailQuery> c, string text, Choice chosen, int limit, string place, CancellationToken ct)
    {
        var empty = new MailList(new Page<MailRow>([], null), false, null);
        if (services.GetService(typeof(MailSessions)) is not MailSessions sessions || services.GetService(typeof(IMailServerFactory)) is null
            || services.GetService(typeof(AccountStore)) is not AccountStore store || services.GetService(typeof(Npgsql.NpgsqlDataSource)) is not Npgsql.NpgsqlDataSource db) return empty;
        var all = await store.ListAsync(c.UserId, ct);
        if (all.Count == 0) return empty;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var limits = services.GetService(typeof(Mail.Reading.ReadLimits)) as Mail.Reading.ReadLimits ?? Mail.Reading.ReadLimits.Default;
        var asked = all.Where(a => chosen.Accounts is null || chosen.Accounts.Contains(a.Id)).ToList();
        var filter = new SearchFilter(chosen.Days, chosen.Since, chosen.Before, chosen.Unread, chosen.Starred, chosen.Attachments);

        var copy = Patterns(text) is { Length: > 0 } words && asked.Count > 0
            ? db.QueryAsync(CopySql, Held, ct, c.UserId, asked.Select(a => a.Id).ToArray(), words, chosen.Unread, chosen.Starred, chosen.Attachments, chosen.Since, chosen.Before, limit)
            : Task.FromResult<List<MailRow>>([]);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(limits.SearchWait);
        // each search ends by itself, also after the page has stopped waiting, so its connection stays usable
        var searches = asked.Select(a =>
        {
            var stop = new CancellationTokenSource(LongestSearch);
            var search = Task.Run(() => AskAsync(sessions, db, c.UserId, a, text, limit, filter, place, stop.Token));
            _ = search.ContinueWith(t => { _ = t.Exception; stop.Dispose(); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return (Account: a, Task: search);
        }).ToList();

        var rows = new List<MailRow>();
        var missing = new List<string>();
        var questions = 0;
        foreach (var (account, search) in searches)
        {
            try
            {
                var answer = await search.WaitAsync(wait.Token);
                rows.AddRange(answer.Rows);
                questions += answer.Questions;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // the code only, never the words of a mail server
                missing.Add(account.Label);
                (services.GetService(typeof(ILogger<ListMail>)) as ILogger<ListMail>)?.LogWarning("The search of account {Account} has no answer: {Code}", account.Id, e is MailServerException m ? m.Code : e.GetType().Name);
            }
        }
        var names = asked.ToDictionary(a => a.Id, a => a.Label);
        var seen = rows.Select(r => (r.AccountId, r.GmailId)).ToHashSet();
        rows.AddRange((await copy).Where(r => !seen.Contains((r.AccountId, r.GmailId))).Select(r => r with { AccountName = names.GetValueOrDefault(r.AccountId, "") }));
        var found = rows
            .Where(r => (!chosen.Unread || !r.Seen) && (!chosen.Starred || r.Starred) && (!chosen.Attachments || r.HasAttachments))
            .Where(r => (chosen.Since is not { } since || (r.Arrived ?? r.Date) >= since) && (chosen.Before is not { } before || (r.Arrived ?? r.Date) < before))
            .OrderByDescending(r => r.Arrived ?? r.Date).Take(limit).ToList();
        (services.GetService(typeof(ILogger<ListMail>)) as ILogger<ListMail>)?.LogInformation("A search took {Milliseconds} ms with {Questions} questions; {Missing} accounts without an answer.", watch.ElapsedMilliseconds, questions, missing.Count);
        return new MailList(new Page<MailRow>(found, null), true, null, [.. all.Select(a => new AccountChip(a.Id, a.Label))], missing.Count > 0 ? missing : null);
    }
}
