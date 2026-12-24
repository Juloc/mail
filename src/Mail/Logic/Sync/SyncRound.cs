using System.Collections.Concurrent;
using Base.Data;
using Base.Web;
using Mail.Data.Mailbox;
using Npgsql;
using Microsoft.Extensions.Logging;

namespace Mail.Sync;

/// <summary>What one round did, for the log and the tests: only numbers, never a subject, a sender or a text.</summary>
/// <param name="Inbox">The id of the inbox, when the round went through it.</param>
/// <param name="Backfilling">True when a folder of the round still has older mail to fetch.</param>
public sealed record SyncResult(int Folders, int Added, int Refreshed, int Removed, int Failed = 0, int Skipped = 0, string? Inbox = null, bool Backfilling = false)
{
    public bool Changed => Added > 0 || Refreshed > 0 || Removed > 0;
}

/// <summary>Which folders a round goes through: all of them, only the inbox (the watcher), or all but the inbox (the slow round while the account's watcher reads it).</summary>
public enum SyncFolders { All, Inbox, AllButInbox }

/// <summary>
/// One sync round for one account of a person (slice D, R2): the folder list, then per folder (inbox first): a fresh folder takes its NEWEST <see cref="MaxNew"/> headers; later rounds take the new ones above the
/// highest UID fetched, then one backfill batch of <see cref="MaxNew"/> older headers below the lowest UID cached until the oldest mail is cached (the folder is then complete). A folder that fails is logged (step, code,
/// role; never a name, address, subject or the server's words) and the round goes on; only an unreadable folder list fails the round. The round also takes the flags of the newest
/// <see cref="Window"/> cached mails of each folder, and the mails that are gone from the server dropped; read and star of all cached mails follow the server's lists of unread and starred ones. Only headers and a snippet are kept, never a text (DECISIONS 5). Every row names its owner (DATA-01, DATA-03).
/// The folder "all mail" is not synced: it holds every mail a second time. The watcher and the slow round may run for one account at once; each folder is written by one of them at a time.
/// </summary>
public sealed class SyncRound(NpgsqlDataSource db, LiveHub live, TimeProvider clock, ILogger<SyncRound> log)
{
    public const int MaxNew = 500, Window = 200;

    /// <summary>The live topic of a person's mail lists; the stream of <c>MailHost</c> subscribes to it.</summary>
    public static string Topic(Guid owner) => "mail:" + owner;

    private readonly ConcurrentDictionary<(Guid Account, string Folder), SemaphoreSlim> _folderLocks = new();

    private async Task<IDisposable> LockAsync(Guid account, string folder, CancellationToken ct)
    {
        var gate = _folderLocks.GetOrAdd((account, folder), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }

    /// <summary>
    /// One writer per folder: the round takes a folder for itself while it copies it, and whoever changes mails (the person, the AI's tools, the clean-up, opening a mail) takes the folders whose copy the step touches,
    /// for as long as it changes the mailbox and the copy. So a round never writes back what it read before the step. All folders of a step are taken at once, in one order (two steps cannot block each other),
    /// and before the step writes anything in its transaction (a round that waits for those rows then never waits for a step that waits for the round).
    /// </summary>
    public async Task<IDisposable> HoldAsync(Guid account, IEnumerable<string> folders, CancellationToken ct)
    {
        var held = new Holding();
        try
        {
            foreach (var folder in folders.Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                held.Add(await LockAsync(account, folder, ct));
        }
        catch
        {
            held.Dispose();
            throw;
        }
        return held;
    }

    private sealed class Holding : IDisposable
    {
        private readonly List<IDisposable> _locks = [];
        public void Add(IDisposable one) => _locks.Add(one);
        public void Dispose()
        {
            foreach (var one in _locks) one.Dispose();
            _locks.Clear();
        }
    }

    /// <summary>
    /// Runs the round. <paramref name="reopen"/> opens a fresh connection (the worker passes the factory); when a folder fails with an error that leaves the connection dead, the round reconnects through it once before the
    /// next folder, and ends for this account (the existing warning, step "reconnect") when that fails too. Without it a dead connection is not repaired. A connection the round opened itself is closed by the round.
    /// </summary>
    public async Task<SyncResult> RunAsync(Guid owner, Guid account, IMailServer server, CancellationToken ct, Func<CancellationToken, Task<IMailServer?>>? reopen = null, SyncFolders which = SyncFolders.All)
    {
        var held = new Held(server);
        try { return await RunCoreAsync(owner, account, held, ct, reopen, which); }
        finally { await held.CloseOwnedAsync(); }
    }

    /// <summary>The connection in use: the caller's own, or one this round opened (and so closes).</summary>
    private sealed class Held(IMailServer server)
    {
        public IMailServer Server { get; private set; } = server;
        private bool _owned;

        public async Task ReplaceAsync(IMailServer fresh) { await CloseOwnedAsync(); Server = fresh; _owned = true; }

        public async Task CloseOwnedAsync() { if (_owned) { _owned = false; await Server.DisposeAsync(); } }
    }

    private async Task<SyncResult> RunCoreAsync(Guid owner, Guid account, Held held, CancellationToken ct, Func<CancellationToken, Task<IMailServer?>>? reopen, SyncFolders which)
    {
        var server = held.Server;
        IReadOnlyList<MailFolder> all;
        try { all = which != SyncFolders.Inbox ? await server.FoldersAsync(ct) : await server.InboxAsync(ct) is { } only ? [only] : []; }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { throw new SyncFailure("folders", e); }
        var folders = all.Where(f => f.Role != "all" && (which != SyncFolders.AllButInbox || f.Role != "inbox")).OrderBy(f => f.Role == "inbox" ? 0 : 1).ToList();
        int added = 0, refreshed = 0, removed = 0, failed = 0, skipped = 0;
        var backfilling = false;
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            using var mine = await LockAsync(account, folder.Id, ct);
            var step = "state";
            try
            {
                await db.ExecAsync("""
                    insert into mail_sync (owner_id, account_id, folder_id, name, role, unread) values ($1, $6, $2, $3, $4, $5)
                    on conflict (account_id, folder_id) do update set name = excluded.name, role = excluded.role, unread = excluded.unread
                    """, ct, owner, folder.Id, folder.Name, folder.Role, folder.Unread, account);
                if (folder.Validity > 0 && await ForgetRenumberedAsync(owner, account, folder, ct))
                    log.LogWarning("Sync of account {Account}, folder role {Role}: the server gave the folder new numbers (UIDVALIDITY); Mail's copy of it is read again.", account, folder.Role);
                var (last, lowUid, complete, refusedAt, refusals, syncedBefore) = (await db.QueryAsync("select last_uid, low_uid, complete, refused_at, refusals, synced_at is not null from mail_sync where owner_id = $1 and account_id = $3 and folder_id = $2",
                    r => (r.GetInt64(0), r.IsDBNull(1) ? (long?)null : r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(3), r.GetInt32(4), r.GetBoolean(5)), ct, owner, folder.Id, account))[0];
                if (refusedAt is { } at && clock.GetUtcNow() < at + Backoff(refusals)) { skipped++; continue; }       // the server refused this folder lately: not asked again yet

                if (lowUid is null)
                {
                    // 1a. a fresh folder: its newest mails first
                    step = "new-headers";
                    var newest = await server.HeadersBeforeAsync(folder.Id, uint.MaxValue, MaxNew, ct);
                    if (newest.Count > 0)
                    {
                        await Upsert(owner, account, folder.Id, newest, ct);
                        added += newest.Count;
                        last = Math.Max(last, newest.Max(h => (long)h.Uid));
                        lowUid = newest.Min(h => (long)h.Uid);
                    }
                    complete = newest.Count < MaxNew;
                    // an inbox that was empty at its first sync: what is there now is new
                    if (syncedBefore) await QueuePicturesAsync(owner, account, folder, newest, ct);
                }
                else
                {
                    // 1b. new mail: only UIDs above the last one fetched (oldest first, so no gap is left; more than MaxNew at once go on in the next round)
                    step = "new-headers";
                    var fresh = await server.HeadersAsync(folder.Id, (uint)last, MaxNew, ct);
                    if (fresh.Count > 0)
                    {
                        await Upsert(owner, account, folder.Id, fresh, ct);
                        added += fresh.Count;
                        last = fresh.Max(h => (long)h.Uid);
                        if (syncedBefore) await QueuePicturesAsync(owner, account, folder, fresh, ct);
                    }

                    // 1c. one backfill batch of older mail, newest to oldest, until the oldest mail of the folder is cached
                    if (!complete)
                    {
                        step = "backfill";
                        var older = await server.HeadersBeforeAsync(folder.Id, (uint)lowUid.Value, MaxNew, ct);
                        if (older.Count > 0)
                        {
                            await Upsert(owner, account, folder.Id, older, ct);
                            added += older.Count;
                            lowUid = Math.Min(lowUid.Value, older.Min(h => (long)h.Uid));
                        }
                        complete = older.Count < MaxNew;
                    }
                }

                // 2. flags of the newest cached mails, and the ones that left the server: ask for the range from the oldest of the window upwards
                step = "flags-window";
                var low = await db.ScalarAsync<long?>("select min(uid) from (select uid from mail_header where owner_id = $1 and account_id = $4 and folder_id = $2 order by uid desc limit $3) w", ct, owner, folder.Id, Window, account);
                if (low is { } from)
                {
                    var now = await server.HeadersAsync(folder.Id, (uint)(from - 1), Window, ct);
                    var upTo = now.Count >= Window ? now.Max(h => (long)h.Uid) : long.MaxValue;      // a full answer says nothing about what lies beyond its last UID
                    var changed = await Update(owner, account, folder.Id, now, ct);
                    refreshed += changed;
                    removed += await db.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $6 and folder_id = $2 and uid >= $3 and uid <= $4 and uid <> all($5)", ct,
                        owner, folder.Id, from, upTo, now.Select(h => (long)h.Uid).ToArray(), account);
                }

                // the newest ones are not all there is: a mail read or starred elsewhere long after it came is told by the server's two lists
                step = "marks";
                var marks = await server.MarksAsync(folder.Id, ct);
                if (folder.Validity == 0 || marks.Validity == 0 || marks.Validity == folder.Validity) refreshed += await MarkAsync(owner, account, folder.Id, marks, ct);

                step = "state";
                await db.ExecAsync("update mail_sync set last_uid = $3, low_uid = $6, complete = $7, synced_at = $4, refused_at = null, refusals = 0 where owner_id = $1 and account_id = $5 and folder_id = $2", ct, owner, folder.Id, last, clock.GetUtcNow(), account, lowUid, complete);
                backfilling |= !complete;

                // 3. the arrival time of the rows that have none yet (cached before Mail kept it), a batch a round, newest first; the time alone is asked for, nothing of the mail
                step = "arrivals";
                var (filled, more) = await FillArrivalsAsync(owner, account, folder.Id, server, ct);
                refreshed += filled;
                backfilling |= more;

                // 4. whom sent mail and drafts are to, for the rows cached before Mail kept it: a batch a round
                if (folder.Role is "sent" or "drafts")
                {
                    step = "recipients";
                    backfilling |= await FillRecipientsAsync(owner, account, folder.Id, server, ct);
                }
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct))
            {
                failed++;
                if (SyncFailure.IsRefusal(e))
                {
                    await RememberRefusalAsync(owner, account, folder.Id, ct);
                    log.LogWarning("Sync of account {Account}, folder role {Role} (IMAP attributes: {Attributes}) refused by the server at {Step}; it is asked again after a back-off.", account, folder.Role, folder.Attributes, step);
                    continue;
                }
                log.LogWarning("Sync of account {Account}, folder role {Role}, failed at {Step}: {Cause}; the other folders go on.", account, folder.Role, step, SyncFailure.Cause(e));
                if (reopen is not null && SyncFailure.IsDeadConnection(e))
                {
                    // the connection is gone: one try to open a new one, else the folders after this one would fail the same way
                    try
                    {
                        var fresh = await reopen(ct) ?? throw new MailServerException("mail.unreachable", "The mail server could not be reached.");
                        await held.ReplaceAsync(fresh);
                        server = fresh;
                    }
                    catch (Exception re) when (!SyncFailure.IsStop(re, ct))
                    {
                        log.LogWarning("Sync of account {Account} ends: the connection is gone and could not be reopened: {Cause}.", account, SyncFailure.Cause(re));
                        break;
                    }
                }
            }
        }

        var result = new SyncResult(folders.Count, added, refreshed, removed, failed, skipped, folders.FirstOrDefault(f => f.Role == "inbox")?.Id, backfilling);
        if (result.Changed) live.PublishRegion(Topic(owner), "mail");          // the open lists ask themselves again, so new mail appears without a reload
        return result;
    }

    // new inbox mail waits for its pictures (decision 62); never the first sync of a folder. Whatever goes wrong here, the round goes on
    private async Task QueuePicturesAsync(Guid owner, Guid account, MailFolder folder, IReadOnlyList<MailHeader> fresh, CancellationToken ct)
    {
        if (folder.Role != "inbox") return;
        try { await Mail.Reading.KeptPictures.QueueAsync(db, clock, owner, account, fresh, ct); }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The new mail of account {Account} could not be noted for its pictures: {Cause}.", account, SyncFailure.Cause(e)); }
    }

    /// <summary>Sets read and star of the folder's cached mails to what the server's lists say, in one statement that writes only the rows that differ.</summary>
    private Task<int> MarkAsync(Guid owner, Guid account, string folder, FolderMarks marks, CancellationToken ct) =>
        db.ExecAsync("""
            with u as (select unnest($4::bigint[]) as uid), s as (select unnest($5::bigint[]) as uid),
            n as (select x.uid, u.uid is null as seen, s.uid is not null as starred from mail_header x left join u on u.uid = x.uid left join s on s.uid = x.uid
                  where x.owner_id = $1 and x.account_id = $2 and x.folder_id = $3 and (x.seen <> (u.uid is null) or x.starred <> (s.uid is not null)))
            update mail_header h set seen = n.seen, starred = n.starred from n where h.owner_id = $1 and h.account_id = $2 and h.folder_id = $3 and h.uid = n.uid
            """, ct, owner, account, folder, marks.Unseen.Select(u => (long)u).ToArray(), marks.Starred.Select(u => (long)u).ToArray());

    /// <summary>Gives up to <see cref="MaxNew"/> cached mails of a folder their arrival time; answers how many and whether there is more to do. A mail the server does not name a time for keeps its Date header as that time, so it is not asked for again.</summary>
    private async Task<(int Filled, bool More)> FillArrivalsAsync(Guid owner, Guid account, string folder, IMailServer server, CancellationToken ct)
    {
        var uids = await db.QueryAsync("select uid from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and arrived is null order by uid desc limit $4",
            static r => r.GetInt64(0), ct, owner, account, folder, MaxNew);
        if (uids.Count == 0) return (0, false);
        var at = await server.ArrivalsAsync(folder, [.. uids.Select(u => (uint)u)], ct);
        var filled = await db.ExecAsync("""
            update mail_header h set arrived = coalesce(n.at, h.date)
            from unnest($4::bigint[], $5::timestamptz[]) as n(uid, at)
            where h.owner_id = $1 and h.account_id = $2 and h.folder_id = $3 and h.uid = n.uid and h.arrived is null
            """, ct, owner, account, folder, uids.ToArray(), uids.Select(u => at.TryGetValue((uint)u, out var time) ? time.ToUniversalTime() : (DateTimeOffset?)null).ToArray());
        return (filled, uids.Count == MaxNew);
    }

    /// <summary>Asks for the heads of up to <see cref="MaxNew"/> mails (sent, drafts) whose recipients are unknown and keeps them; answers whether there is more. A mail the server does not give again gets an empty line, so it is not asked for twice.</summary>
    private async Task<bool> FillRecipientsAsync(Guid owner, Guid account, string folder, IMailServer server, CancellationToken ct)
    {
        var uids = await db.QueryAsync("select uid from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and to_text is null order by uid desc limit $4",
            static r => r.GetInt64(0), ct, owner, account, folder, MaxNew);
        if (uids.Count == 0) return false;
        var heads = await server.HeadersOfAsync(folder, [.. uids.Select(u => (uint)u).Order()], ct);
        var to = heads.GroupBy(h => (long)h.Uid).ToDictionary(g => g.Key, g => g.First().To);
        await db.ExecAsync("""
            update mail_header h set to_text = n.to_text
            from unnest($4::bigint[], $5::text[]) as n(uid, to_text)
            where h.owner_id = $1 and h.account_id = $2 and h.folder_id = $3 and h.uid = n.uid
            """, ct, owner, account, folder, uids.ToArray(), uids.Select(u => to.GetValueOrDefault(u, "")).ToArray());
        return uids.Count == MaxNew;
    }

    /// <summary>
    /// Compares the folder's UIDVALIDITY with the one written down. When it changed, everything that remembers a UID of this folder goes, in one statement: the cached headers and the state (the folder fills again newest first),
    /// the Undo of a read or star change in this folder (a move's Undo stays: it finds its mails by their Gmail id), for the inbox the tidy proposals and answers (their mails are never judged again; a moved one stays for its Undo, under a number no mail has), and the marks "from here on" of the clean-up and the coupons, which are set anew, so
    /// old mail is never sorted. True when the folder was forgotten.
    /// </summary>
    private async Task<bool> ForgetRenumberedAsync(Guid owner, Guid account, MailFolder folder, CancellationToken ct)
    {
        var known = (await db.QueryAsync("select uid_validity from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), ct, owner, account, folder.Id))[0];
        if (known == folder.Validity) return false;
        if (known is null)
        {
            await db.ExecAsync("update mail_sync set uid_validity = $4 where owner_id = $1 and account_id = $2 and folder_id = $3", ct, owner, account, folder.Id, (long)folder.Validity);
            return false;
        }
        await db.ExecAsync("""
            with headers as (delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3),
            kept as (
                insert into mail_tidy_leave (owner_id, account_id, gmail_id)
                select owner_id, account_id, gmail_id from mail_tidy where $5 and owner_id = $1 and account_id = $2 and state not in ('moved', 'undone') and gmail_id <> ''
                on conflict do nothing),
            answers as (delete from mail_tidy where $5 and owner_id = $1 and account_id = $2 and state not in ('moved', 'undone')),
            flags as (delete from mail_undo where owner_id = $1 and account_id = $2 and folder_id = $3 and kind = 'flag'),
            moves as (
                update mail_tidy t set uid = n.uid
                from (select id, least((select min(uid) from mail_tidy where account_id = $2), 0) - row_number() over (order by uid) as uid
                      from mail_tidy where owner_id = $1 and account_id = $2 and state in ('moved', 'undone')) n
                where $5 and t.id = n.id),
            marks as (update mail_account set tidy_from_uid = case when $5 then null else tidy_from_uid end, coupon_from_uid = case when coupon_mark_folder = $3 then null else coupon_from_uid end
                      where owner_id = $1 and id = $2)
            update mail_sync set uid_validity = $4, last_uid = 0, low_uid = null, complete = false, synced_at = null where owner_id = $1 and account_id = $2 and folder_id = $3
            """, ct, owner, account, folder.Id, (long)folder.Validity, folder.Role == "inbox");
        return true;
    }

    /// <summary>How long a refused folder is left alone: 1 hour, doubling with each refusal in a row, at most 1 day.</summary>
    public static TimeSpan Backoff(int refusals) => TimeSpan.FromHours(Math.Min(24, Math.Pow(2, Math.Clamp(refusals - 1, 0, 5))));

    private Task RememberRefusalAsync(Guid owner, Guid account, string folder, CancellationToken ct) =>
        db.ExecAsync("update mail_sync set refused_at = $4, refusals = refusals + 1 where owner_id = $1 and account_id = $3 and folder_id = $2", ct, owner, folder, account, clock.GetUtcNow());

    private Task Upsert(Guid owner, Guid account, string folder, IReadOnlyList<MailHeader> headers, CancellationToken ct) =>
        db.ExecAsync(UpsertSql, ct, UpsertArgs(owner, account, folder, headers));

    /// <summary>The one way heads of mails are written to the cache: the sync, and an Undo that moved mails back (F2) inside its own transaction.</summary>
    internal const string UpsertSql = """
        insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size, arrived, to_text)
        select $1, $14, $2, * from unnest($3::bigint[], $4::text[], $5::text[], $6::text[], $7::text[], $8::timestamptz[], $9::text[], $10::boolean[], $11::boolean[], $12::boolean[], $13::bigint[], $15::timestamptz[], $16::text[])
        on conflict (account_id, folder_id, uid) do update set gmail_id = excluded.gmail_id, thread_id = excluded.thread_id, from_text = excluded.from_text, subject = excluded.subject,
          date = excluded.date, snippet = excluded.snippet, seen = excluded.seen, starred = excluded.starred, has_attachments = excluded.has_attachments, size = excluded.size,
          arrived = coalesce(excluded.arrived, mail_header.arrived), to_text = excluded.to_text
        """;

    internal static object?[] UpsertArgs(Guid owner, Guid account, string folder, IReadOnlyList<MailHeader> headers) =>
    [
        owner, folder, headers.Select(h => (long)h.Uid).ToArray(), headers.Select(h => h.GmailId).ToArray(), headers.Select(h => h.ThreadId).ToArray(),
        headers.Select(h => h.From).ToArray(), headers.Select(h => h.Subject).ToArray(), headers.Select(h => h.Date.ToUniversalTime()).ToArray(),
        headers.Select(h => h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet).ToArray(),      // never more than the snippet (DECISIONS 5)
        headers.Select(h => h.Seen).ToArray(), headers.Select(h => h.Starred).ToArray(), headers.Select(h => h.HasAttachments).ToArray(), headers.Select(h => h.Size).ToArray(), account, headers.Select(h => h.Arrived?.ToUniversalTime()).ToArray(),
        headers.Select(h => h.To.Length > 1000 ? h.To[..1000] : h.To).ToArray(),
    ];

    /// <summary>Writes the flags of the cached mails that the server still has; returns how many changed.</summary>
    private Task<int> Update(Guid owner, Guid account, string folder, IReadOnlyList<MailHeader> headers, CancellationToken ct) =>
        headers.Count == 0 ? Task.FromResult(0) : db.ExecAsync("""
            update mail_header h set seen = n.seen, starred = n.starred
            from unnest($3::bigint[], $4::boolean[], $5::boolean[]) as n(uid, seen, starred)
            where h.owner_id = $1 and h.account_id = $6 and h.folder_id = $2 and h.uid = n.uid and (h.seen <> n.seen or h.starred <> n.starred)
            """, ct, owner, folder, headers.Select(h => (long)h.Uid).ToArray(), headers.Select(h => h.Seen).ToArray(), headers.Select(h => h.Starred).ToArray(), account);
}

/// <summary>A failure of a sync step with its name (folders, state, new-headers, backfill, flags-window), so the log says where. <see cref="Cause"/> never holds a message text: only the code and the kinds.</summary>
public sealed class SyncFailure(string step, Exception inner) : Exception("The sync failed at " + step, inner)
{
    public string Step { get; } = step;

    /// <summary>True when the exception is the stop of the worker (its token); a cancellation of anything else (a connect limit) is a failure.</summary>
    public static bool IsStop(Exception e, CancellationToken ct) => e is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>True when the mail server itself refused a command (IMAP NO or BAD, code mail.imap_command): asking again at once would get the same answer.</summary>
    public static bool IsRefusal(Exception e) => e switch { SyncFailure f => IsRefusal(f.InnerException!), MailServerException m => m.Code == "mail.imap_command", _ => false };

    /// <summary>True when the failure leaves the IMAP connection unusable: a protocol error, a broken stream, or "not connected" (MailKit's own types, or the codes the server class gives them). A refusal (NO or BAD) is not.</summary>
    public static bool IsDeadConnection(Exception e) => e switch
    {
        SyncFailure f => IsDeadConnection(f.InnerException!),
        MailServerException m => m.Code is "mail.imap_protocol" or "mail.unreachable" || (m.InnerException is { } i && IsDeadConnection(i)),
        MailKit.Net.Imap.ImapProtocolException or System.IO.IOException or MailKit.ServiceNotConnectedException => true,
        _ => false,
    };

    /// <summary>The cause for a log line: the code of a mail server fault and the kinds down the chain, else the type; a cancellation that is not a stop says "canceled".</summary>
    public static string Cause(Exception e) => e switch
    {
        SyncFailure f => Cause(f.InnerException!),
        MailServerException m => $"{m.Code} ({MailServerException.Kinds(m)})",
        OperationCanceledException => "canceled (a limit of time, not a stop)",
        _ => $"{e.GetType().Name} ({MailServerException.Kinds(e)})",
    };
}
