using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;

namespace Mail.Inbox;

/// <summary>
/// The search of the lists: Gmail's search over all mail of the chosen accounts and Mail's own copy, answered in pages like any list. The hits (at most <see cref="SearchAnswer.Most"/>) are kept per person and question
/// (<see cref="SearchStore"/>); a page reads only its own rows, from the copy where it holds them. An order of words needs every hit's head once. Only the caller's accounts are asked and only the caller's rows read.
/// </summary>
public sealed partial class ListMail
{
    // the rows of Mail's copy for hits of Gmail, by their ids: the copy in the place shown, else the one in the inbox, else any; never one in the trash or the spam. $1 owner, $2 account, $3 ids, $4 place
    private const string KnownSql = """
        select distinct on (h.gmail_id) h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, '', h.gmail_id, h.row_id, coalesce(h.arrived, h.date), coalesce(h.to_text, '')
        from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
        where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = any($3) and s.role not in ('trash', 'junk')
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

    // a search in an order of words: all its hits are sorted here, by the same words the cache sorts by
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

    /// <summary>The person's words as patterns that match themselves only: no wildcard of theirs, no regular expression.</summary>
    private static string[] Patterns(string text) =>
        [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('"')).Where(w => w.Length > 0).Select(w => "%" + w.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")];

    // the search as it is asked, or the person's last answer to the very same question (a further page, the list beside a mail); a list beside a mail is told of a failure instead of breaking
    private async ValueTask<Result<MailList>> Searched(Call<MailQuery> c, string text, Choice chosen, int limit, string place, string sort)
    {
        if (services.GetService(typeof(MailSessions)) is not MailSessions sessions || services.GetService(typeof(IMailServerFactory)) is null
            || services.GetService(typeof(AccountStore)) is not AccountStore accounts || services.GetService(typeof(Npgsql.NpgsqlDataSource)) is not Npgsql.NpgsqlDataSource db)
            return new MailList(new Page<MailRow>([], null), false, null);
        var store = services.GetService(typeof(SearchStore)) as SearchStore;
        var key = string.Join('\u001f', place, text, chosen.Unread, chosen.Starred, chosen.Attachments, string.Join(',', chosen.Accounts ?? []), chosen.Since, chosen.Before);
        try
        {
            var answer = c.In.Remembered || c.In.Page > 1 ? store?.Get(c.UserId, c.Caller.SessionId, key) : null;
            if (answer is null)
            {
                if (await Ask(c, sessions, accounts, db, text, chosen, place, c.Ct) is not { } asked) return new MailList(new Page<MailRow>([], null), false, null);
                answer = asked;
                // beside a mail a list with a hole in it is not shown: the mail stands alone, and the next click asks again
                if (c.In.Remembered && answer.Missing is not null) return Failed();
                store?.Put(c.UserId, c.Caller.SessionId, key, answer);
            }
            return await PageAsync(c, sessions, db, answer, limit, place, sort);
        }
        catch (Exception e) when (c.In.Remembered && !c.Ct.IsCancellationRequested)
        {
            // the code only, never the words of a mail server
            Log?.LogWarning("The search for the list beside a mail failed: {Code}", Code(e));
            return Failed();
        }

        static Error Failed() => new(ErrorKind.BadGateway, "mail.server_failed", "The mailbox did not answer.");
    }

    private ILogger<ListMail>? Log => services.GetService(typeof(ILogger<ListMail>)) as ILogger<ListMail>;

    private static string Code(Exception e) => e is MailServerException m ? m.Code : e.GetType().Name;

    private Mail.Reading.ReadLimits Limits => services.GetService(typeof(Mail.Reading.ReadLimits)) as Mail.Reading.ReadLimits ?? Mail.Reading.ReadLimits.Default;

    // one account: Gmail's hits, newest first, placed by what Mail's copy knows of them. A hit the copy does not hold is placed beside its neighbour and read only when its page is asked
    private static async Task<(List<SearchEntry> Hits, bool More, int Questions)> AskAsync(MailSessions sessions, Npgsql.NpgsqlDataSource db, Guid owner, MailAccount account, string text, Choice chosen, SearchFilter filter, string place, CancellationToken ct)
    {
        await using var server = await sessions.OpenAsync(owner, account.Id, ct) ?? throw new MailServerException("mail.not_connected", "No mailbox is connected.");
        var found = await server.SearchHitsAsync(text, SearchAnswer.Most + 1, filter, ct);
        var ids = found.Select(h => h.GmailId).Where(i => i.Length > 0).Distinct().ToArray();
        var known = ids.Length == 0 ? [] : (await db.QueryAsync(KnownSql, Held, ct, owner, account.Id, ids, place)).ToDictionary(r => r.GmailId, StringComparer.Ordinal);
        // a server without lasting ids, or an account the copy knows nothing of: nothing says where a hit belongs, so its head is read now
        var heads = new Dictionary<(string, long), MailRow>();
        foreach (var group in found.Where(h => h.GmailId.Length == 0 || known.Count == 0).GroupBy(h => h.FolderId))
            foreach (var head in await server.HeadersOfAsync(group.Key, [.. group.Select(x => x.Uid).Order()], ct))
                heads[(group.Key, head.Uid)] = Row(head, account);
        var at = known.Count > 0 ? found.Select(h => known.GetValueOrDefault(h.GmailId)).FirstOrDefault(r => r is not null) is { } newest ? newest.Arrived ?? newest.Date : DateTimeOffset.MaxValue : DateTimeOffset.MaxValue;
        var hits = new List<SearchEntry>(found.Count);
        foreach (var h in found)
        {
            MailRow? row = null;
            if (known.TryGetValue(h.GmailId, out var copy))
            {
                at = copy.Arrived ?? copy.Date;
                if (!Fits(copy, chosen)) continue;
            }
            else if (heads.TryGetValue((h.FolderId, h.Uid), out row))
            {
                at = row.Arrived ?? row.Date;
                if (!Fits(row, chosen)) continue;
            }
            else if (h.GmailId.Length == 0 || known.Count == 0) continue;
            hits.Add(new SearchEntry(account.Id, h.GmailId, h.FolderId, h.Uid, at, row));
        }
        return (hits, found.Count > SearchAnswer.Most, (server as ICountsQuestions)?.Questions ?? 0);
    }

    private static bool Fits(MailRow r, Choice chosen) => (!chosen.Unread || !r.Seen) && (!chosen.Starred || r.Starred) && (!chosen.Attachments || r.HasAttachments)
        && (chosen.Since is not { } since || (r.Arrived ?? r.Date) >= since) && (chosen.Before is not { } before || (r.Arrived ?? r.Date) < before);

    private static MailRow Row(MailHeader h, MailAccount account) =>
        new(h.FolderId, h.Uid, h.From, h.Subject, h.Date, h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet, h.Seen, h.Starred, h.HasAttachments, account.Id, account.Label, h.GmailId, Arrived: h.Arrived, To: h.To);

    /// <summary>
    /// Mail's own copy and Gmail's search over all mail of the chosen accounts, all at the same time on ready connections; the filters go into Gmail's question. After the wait the page answers with what is there and names the
    /// accounts whose Gmail has not answered (<see cref="MailList.Missing"/>). Null: a person without an account.
    /// </summary>
    private async ValueTask<SearchAnswer?> Ask(Call<MailQuery> c, MailSessions sessions, AccountStore store, Npgsql.NpgsqlDataSource db, string text, Choice chosen, string place, CancellationToken ct)
    {
        var all = await store.ListAsync(c.UserId, ct);
        if (all.Count == 0) return null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var asked = all.Where(a => chosen.Accounts is null || chosen.Accounts.Contains(a.Id)).ToList();
        var filter = new SearchFilter(chosen.Days, chosen.Since, chosen.Before, chosen.Unread, chosen.Starred, chosen.Attachments);

        var copy = Patterns(text) is { Length: > 0 } words && asked.Count > 0
            ? db.QueryAsync(CopySql, Held, ct, c.UserId, asked.Select(a => a.Id).ToArray(), words, chosen.Unread, chosen.Starred, chosen.Attachments, chosen.Since, chosen.Before, SearchAnswer.Most + 1)
            : Task.FromResult<List<MailRow>>([]);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(Limits.SearchWait);
        // each search ends by itself, also after the page has stopped waiting, so its connection stays usable
        var searches = asked.Select(a =>
        {
            var stop = new CancellationTokenSource(LongestSearch);
            var search = Task.Run(() => AskAsync(sessions, db, c.UserId, a, text, chosen, filter, place, stop.Token));
            _ = search.ContinueWith(t => { _ = t.Exception; stop.Dispose(); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return (Account: a, Task: search);
        }).ToList();

        var hits = new List<SearchEntry>();
        var missing = new List<string>();
        var (questions, more) = (0, false);
        foreach (var (account, search) in searches)
        {
            try
            {
                var answer = await search.WaitAsync(wait.Token);
                hits.AddRange(answer.Hits);
                questions += answer.Questions;
                more |= answer.More;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // the code only, never the words of a mail server
                missing.Add(account.Label);
                Log?.LogWarning("The search of account {Account} has no answer: {Code}", account.Id, Code(e));
            }
        }
        var mine = await copy;
        more |= mine.Count > SearchAnswer.Most;
        var seen = hits.Select(h => (h.Account, h.GmailId)).ToHashSet();
        hits.AddRange(mine.Where(r => r.GmailId.Length == 0 || !seen.Contains((r.AccountId, r.GmailId)))
            .Select(r => new SearchEntry(r.AccountId, r.GmailId, r.FolderId, r.Uid, r.Arrived ?? r.Date, r.GmailId.Length == 0 ? r : null)));
        var newest = hits.OrderByDescending(h => h.At).ToList();          // a stable sort: an account's own order stays among equals
        more |= newest.Count > SearchAnswer.Most;
        if (newest.Count > SearchAnswer.Most) newest.RemoveRange(SearchAnswer.Most, newest.Count - SearchAnswer.Most);
        Log?.LogInformation("A search took {Milliseconds} ms with {Questions} questions; {Missing} accounts without an answer.", watch.ElapsedMilliseconds, questions, missing.Count);
        return new SearchAnswer(newest, more, missing.Count > 0 ? missing : null, [.. all.Select(a => new AccountChip(a.Id, a.Label))]);
    }

    // the page asked of a kept answer, in the order asked
    private async ValueTask<MailList> PageAsync(Call<MailQuery> c, MailSessions sessions, Npgsql.NpgsqlDataSource db, SearchAnswer answer, int limit, string place, string sort)
    {
        var missing = new List<string>(answer.Missing ?? []);
        var names = answer.Accounts.ToDictionary(a => a.Id, a => a.Label);
        var open = c.In.Open is { Locate: true } o ? o : null;
        var asked = Math.Max(1, c.In.Page);

        // an order of words needs every head; the date's order only the page's
        var hits = answer.Hits;
        List<MailRow>? sorted = null;
        if (sort != MailSort.Date) sorted = Sorted(await RowsAsync(c, sessions, db, hits, names, place, missing), sort, c.In.Ascending);
        else if (c.In.Ascending) hits = [.. hits.Reverse()];

        var total = sorted?.Count ?? hits.Count;
        var pages = Math.Max(1, (total + limit - 1) / limit);
        var number = Math.Min(asked, pages);
        if (open is not null)
        {
            var at = -1;
            for (var i = 0; i < total && at < 0; i++)
                if (sorted is not null ? sorted[i].AccountId == open.Account && sorted[i].GmailId == open.Id : hits[i].Account == open.Account && hits[i].GmailId == open.Id) at = i;
            if (at >= 0) number = at / limit + 1;
        }
        var from = (number - 1) * limit;
        var rows = sorted is not null ? sorted.Skip(from).Take(limit).ToList() : await RowsAsync(c, sessions, db, [.. hits.Skip(from).Take(limit)], names, place, missing);
        return new MailList(new Page<MailRow>(rows, null), true, null, answer.Accounts, missing.Count > 0 ? [.. missing.Distinct()] : null, total, number, answer.More);
    }

    // the rows of these hits, in their order: Mail's copy, else the head held, else read from the server now (and held). A mail that is gone is left out
    private async ValueTask<List<MailRow>> RowsAsync(Call<MailQuery> c, MailSessions sessions, Npgsql.NpgsqlDataSource db, IReadOnlyList<SearchEntry> hits, Dictionary<Guid, string> names, string place, List<string> missing)
    {
        var copy = new Dictionary<(Guid, string), MailRow>();
        foreach (var account in hits.Where(h => h.GmailId.Length > 0).GroupBy(h => h.Account))
            foreach (var r in await db.QueryAsync(KnownSql, Held, c.Ct, c.UserId, account.Key, account.Select(h => h.GmailId).Distinct().ToArray(), place))
                copy[(account.Key, r.GmailId)] = r;

        var unread = hits.Where(h => h.Row is null && !copy.ContainsKey((h.Account, h.GmailId))).GroupBy(h => h.Account).ToList();
        if (unread.Count > 0)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
            wait.CancelAfter(Limits.SearchWait);
            var accounts = await ((AccountStore)services.GetService(typeof(AccountStore))!).ListAsync(c.UserId, c.Ct);
            foreach (var group in unread)
            {
                if (accounts.FirstOrDefault(a => a.Id == group.Key) is not { } account) continue;
                try
                {
                    await using var server = await sessions.OpenAsync(c.UserId, account.Id, wait.Token) ?? throw new MailServerException("mail.not_connected", "No mailbox is connected.");
                    foreach (var folder in group.GroupBy(h => h.FolderId))
                    {
                        var heads = (await server.HeadersOfAsync(folder.Key, [.. folder.Select(h => (uint)h.Uid).Order()], wait.Token)).ToDictionary(h => (long)h.Uid);
                        foreach (var hit in folder)
                            if (heads.TryGetValue(hit.Uid, out var head)) hit.Row = Row(head, account);
                    }
                }
                catch (Exception e) when (!c.Ct.IsCancellationRequested)
                {
                    missing.Add(account.Label);
                    Log?.LogWarning("The heads of a search of account {Account} have no answer: {Code}", account.Id, Code(e));
                }
            }
        }
        var rows = new List<MailRow>(hits.Count);
        foreach (var hit in hits)
            if ((copy.GetValueOrDefault((hit.Account, hit.GmailId)) ?? hit.Row) is { } row) rows.Add(row with { AccountName = names.GetValueOrDefault(hit.Account, "") });
        return rows;
    }
}
