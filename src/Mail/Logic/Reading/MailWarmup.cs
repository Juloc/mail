using System.Collections.Concurrent;
using Base.Data;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// What happens beside a list page, never waited for: one connection per account is made ready (with its folders), and the texts of the newest inbox mails are read into <see cref="MailMemory"/>, then their conversations (which
/// mails belong to each, and the texts of the newest older ones), so opening one is immediate. One conversation at a time, and the connection is handed back after each, so a press of the person is not kept waiting.
/// Read-only, so nothing is marked. A fault is only noted by its kind: opening a mail tries again.
/// </summary>
public sealed class MailWarmup(NpgsqlDataSource db, MailSessions sessions, MailMemory memory, MailTexts texts, TimeProvider clock, ILogger<MailWarmup> log) : IAsyncDisposable
{
    public const int Newest = 20;
    public const int Older = 10;           // at most so many mails of a conversation, the newest: what the page shows first
    private const int AtOnce = 5;          // between two chunks the connection is handed back, so a click of the person does not wait
    private static readonly TimeSpan Again = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<(Guid Owner, Guid Account), (DateTimeOffset At, Task Work)> _runs = new();
    private readonly CancellationTokenSource _stop = new();

    public void Start(Guid owner, IEnumerable<Guid> accounts)
    {
        using var flow = ExecutionContext.SuppressFlow();          // the request's own counts and cancel stay with the request
        foreach (var account in accounts)
        {
            var key = (owner, account);
            var now = clock.GetUtcNow();
            if (_runs.TryGetValue(key, out var last) && (!last.Work.IsCompleted || now - last.At < Again)) continue;
            var work = new Task<Task>(() => RunAsync(owner, account));
            if (_runs.TryGetValue(key, out last) ? _runs.TryUpdate(key, (now, work.Unwrap()), last) : _runs.TryAdd(key, (now, work.Unwrap()))) work.Start(TaskScheduler.Default);
        }
    }

    /// <summary>Done when everything started so far has ended.</summary>
    public Task DrainedAsync() => Task.WhenAll(_runs.Values.Select(r => r.Work));

    private async Task RunAsync(Guid owner, Guid account)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(Limit);
            var ready = false;
            await using (var server = await sessions.OpenAsync(owner, account, limit.Token))
            {
                if (server is null) return;
                if (sessions.IsReal(server))
                {
                    await server.RolesAsync(limit.Token);
                    ready = true;
                }
            }
            if (!ready) return;          // a stand-in mailbox of a test has nothing to warm
            var newest = await db.QueryAsync("""
                select h.folder_id, h.uid, h.gmail_id, h.thread_id from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id
                where h.owner_id = $1 and h.account_id = $2 and s.role = 'inbox' and h.gmail_id <> ''
                order by coalesce(h.arrived, h.date) desc limit $3
                """, static r => (Ref: new ThreadRef(r.GetString(0), (uint)r.GetInt64(1), r.GetString(2)), Thread: r.GetString(3)), limit.Token, owner, account, Newest);
            await texts.FillAsync(memory, owner, account, newest.Select(r => r.Ref.GmailId), limit.Token);
            foreach (var chunk in newest.Select(r => r.Ref).Where(r => memory.Get(owner, account, r.GmailId) is null).Chunk(AtOnce))
            {
                await using var server = await sessions.OpenAsync(owner, account, limit.Token);
                if (server is null) return;
                foreach (var mail in await server.ReadThreadAsync(chunk, limit.Token)) memory.Put(owner, account, mail);
            }
            foreach (var thread in newest.Select(r => r.Thread).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal))
                await ConversationAsync(owner, account, thread, limit.Token);
        }
        catch (Exception e) when (!_stop.IsCancellationRequested)
        {
            log.LogInformation("Making account {Account} ready did not work: {Code}", account, e is MailServerException m ? m.Code : e.GetType().Name);
        }
        catch (Exception) { /* the app stops: whatever a mailbox still answers then (unreachable, cancelled) is nobody's fault, and throwing it here made the stop itself fail */ }
    }

    private async Task ConversationAsync(Guid owner, Guid account, string thread, CancellationToken ct)
    {
        var members = memory.Thread(owner, account, thread);
        if (members is not null && members.All(m => memory.Get(owner, account, m.GmailId) is not null)) return;
        var copies = await CachedMail.ThreadAsync(db, owner, account, thread, ct);
        await using var server = await sessions.OpenAsync(owner, account, ct);
        if (server is null) return;
        if (members is null) memory.PutThread(owner, account, thread, members = await server.ThreadMembersAsync(thread, ct));
        var older = MailReader.Merge(copies, members, thread).DistinctBy(c => c.GmailId).OrderByDescending(c => c.Date).Take(Older)
            .Where(c => memory.Get(owner, account, c.GmailId) is null).Select(c => CachedMail.RefOf(copies, c.GmailId)).ToList();
        if (older.Count > 0)
            foreach (var mail in await server.ReadThreadAsync(older, ct)) memory.Put(owner, account, mail);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await DrainedAsync(); }
        catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
