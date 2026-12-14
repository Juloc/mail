using Base.Data;
using Base.Web;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Sync;

/// <summary>What one round did, for the log and the tests: only numbers, never a subject, a sender or a text.</summary>
public sealed record SyncResult(int Folders, int Added, int Refreshed, int Removed)
{
    public bool Changed => Added > 0 || Refreshed > 0 || Removed > 0;
}

/// <summary>
/// One sync round for one account of a person (slice D, R2): the folder list, the new headers of every folder since the last UID that was fetched (at most <see cref="MaxNew"/> a round), the flags of the newest
/// <see cref="Window"/> cached mails of each folder, and the mails that are gone from the server dropped. Only headers and a snippet are kept, never a text (DECISIONS 5). Every row names its owner (DATA-01, DATA-03).
/// The folder "all mail" is not synced: it holds every mail a second time.
/// </summary>
public sealed class SyncRound(NpgsqlDataSource db, LiveHub live, TimeProvider clock)
{
    public const int MaxNew = 500, Window = 200;

    /// <summary>The live topic of a person's mail lists; the stream of <c>MailHost</c> subscribes to it.</summary>
    public static string Topic(Guid owner) => "mail:" + owner;

    public async Task<SyncResult> RunAsync(Guid owner, Guid account, IMailServer server, CancellationToken ct)
    {
        var folders = (await server.FoldersAsync(ct)).Where(f => f.Role != "all").ToList();
        int added = 0, refreshed = 0, removed = 0;
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            await db.ExecAsync("""
                insert into mail_sync (owner_id, account_id, folder_id, name, role, unread) values ($1, $6, $2, $3, $4, $5)
                on conflict (account_id, folder_id) do update set name = excluded.name, role = excluded.role, unread = excluded.unread
                """, ct, owner, folder.Id, folder.Name, folder.Role, folder.Unread, account);

            // 1. new mail: only UIDs above the last one fetched
            var last = await db.ScalarAsync<long>("select last_uid from mail_sync where owner_id = $1 and account_id = $3 and folder_id = $2", ct, owner, folder.Id, account);
            var fresh = await server.HeadersAsync(folder.Id, (uint)last, MaxNew, ct);
            if (fresh.Count > 0)
            {
                await Upsert(owner, account, folder.Id, fresh, ct);
                added += fresh.Count;
                last = fresh.Max(h => (long)h.Uid);
            }

            // 2. flags of the newest cached mails, and the ones that left the server: ask for the range from the oldest of the window upwards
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

            await db.ExecAsync("update mail_sync set last_uid = $3, synced_at = $4 where owner_id = $1 and account_id = $5 and folder_id = $2", ct, owner, folder.Id, last, clock.GetUtcNow(), account);
        }

        var result = new SyncResult(folders.Count, added, refreshed, removed);
        if (result.Changed) live.PublishRegion(Topic(owner), "mail");          // the open lists ask themselves again, so new mail appears without a reload
        return result;
    }

    private Task Upsert(Guid owner, Guid account, string folder, IReadOnlyList<MailHeader> headers, CancellationToken ct) =>
        db.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            select $1, $14, $2, * from unnest($3::bigint[], $4::text[], $5::text[], $6::text[], $7::text[], $8::timestamptz[], $9::text[], $10::boolean[], $11::boolean[], $12::boolean[], $13::bigint[])
            on conflict (account_id, folder_id, uid) do update set gmail_id = excluded.gmail_id, thread_id = excluded.thread_id, from_text = excluded.from_text, subject = excluded.subject,
              date = excluded.date, snippet = excluded.snippet, seen = excluded.seen, starred = excluded.starred, has_attachments = excluded.has_attachments, size = excluded.size
            """, ct, owner, folder, headers.Select(h => (long)h.Uid).ToArray(), headers.Select(h => h.GmailId).ToArray(), headers.Select(h => h.ThreadId).ToArray(),
            headers.Select(h => h.From).ToArray(), headers.Select(h => h.Subject).ToArray(), headers.Select(h => h.Date.ToUniversalTime()).ToArray(),
            headers.Select(h => h.Snippet.Length > 200 ? h.Snippet[..200] : h.Snippet).ToArray(),      // never more than the snippet (DECISIONS 5)
            headers.Select(h => h.Seen).ToArray(), headers.Select(h => h.Starred).ToArray(), headers.Select(h => h.HasAttachments).ToArray(), headers.Select(h => h.Size).ToArray(), account);

    /// <summary>Writes the flags of the cached mails that the server still has; returns how many changed.</summary>
    private Task<int> Update(Guid owner, Guid account, string folder, IReadOnlyList<MailHeader> headers, CancellationToken ct) =>
        headers.Count == 0 ? Task.FromResult(0) : db.ExecAsync("""
            update mail_header h set seen = n.seen, starred = n.starred
            from unnest($3::bigint[], $4::boolean[], $5::boolean[]) as n(uid, seen, starred)
            where h.owner_id = $1 and h.account_id = $6 and h.folder_id = $2 and h.uid = n.uid and (h.seen <> n.seen or h.starred <> n.starred)
            """, ct, owner, folder, headers.Select(h => (long)h.Uid).ToArray(), headers.Select(h => h.Seen).ToArray(), headers.Select(h => h.Starred).ToArray(), account);
}
