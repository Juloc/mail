using System.Collections.Concurrent;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// Marks opened mails read at the server after the page has been answered (Mail's copy says read at once). The same way as every read mark (<see cref="Organizer"/>): the folders are held so no sync round writes over it,
/// and the numbers are asked by the ids right before. When it fails, the copy says unread again and the next sync puts the truth back. What the person marks unread meanwhile is left alone (<see cref="Cancel"/>).
/// One account's marks go one after the other; only codes in the log.
/// </summary>
public sealed class ReadMarks(NpgsqlDataSource db, MailSessions sessions, SyncRound round, MailMemory memory, ReadLimits limits, ILogger<ReadMarks> log) : IAsyncDisposable
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);          // for the folder: a sync round may hold it

    private readonly ConcurrentDictionary<(Guid Account, string Id), byte> _waiting = new();
    private readonly Dictionary<Guid, Task> _last = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();

    private const int MostOpenings = 500;
    private static readonly TimeSpan OpeningKept = TimeSpan.FromHours(1);
    private readonly Dictionary<(Guid Owner, Guid Opening), (HashSet<string> Settled, long At)> _openings = [];

    /// <summary>
    /// Which of the mails shown this opening of a page may still mark: each once. The page itself (<paramref name="page"/>) begins the opening with what was read already; its part, asked later and again after a reconnect, only
    /// adds mails shown for the first time. An opening nobody knows (any more) marks nothing, so a mail the person marked unread meanwhile stays unread.
    /// </summary>
    public HashSet<string> Once(Guid owner, Guid opening, bool page, IEnumerable<string> alreadyRead, IEnumerable<string> shown)
    {
        lock (_openings)
        {
            foreach (var old in _openings.Where(o => System.Diagnostics.Stopwatch.GetElapsedTime(o.Value.At) > OpeningKept).Select(o => o.Key).ToList()) _openings.Remove(old);
            if (page)
            {
                if (_openings.Count >= MostOpenings) _openings.Remove(_openings.MinBy(o => o.Value.At).Key);
                _openings[(owner, opening)] = (new HashSet<string>(alreadyRead, StringComparer.Ordinal), System.Diagnostics.Stopwatch.GetTimestamp());
            }
            return _openings.TryGetValue((owner, opening), out var known) ? shown.Where(known.Settled.Add).ToHashSet(StringComparer.Ordinal) : [];
        }
    }

    public void Add(Guid owner, Guid account, IReadOnlyList<(string Folder, string Id)> unread, IReadOnlyList<string> copyFolders)
    {
        foreach (var (_, id) in unread) _waiting[(account, id)] = 0;
        lock (_gate)
        {
            var before = _last.GetValueOrDefault(account, Task.CompletedTask);
            using var flow = ExecutionContext.SuppressFlow();          // nothing of the request (its counts, its cancel) goes along
            _last[account] = Task.Run(async () =>
            {
                await before;
                await MarkAsync(owner, account, unread, copyFolders);
            });
        }
    }

    /// <summary>The person (or the AI) is about to mark these unread: a mark that still waits for them must not come after.</summary>
    public void Cancel(Guid account, IEnumerable<string> ids)
    {
        foreach (var id in ids) _waiting.TryRemove((account, id), out _);
    }

    /// <summary>Done when everything added so far has been tried.</summary>
    public Task DrainedAsync()
    {
        lock (_gate) return Task.WhenAll(_last.Values);
    }

    private async Task MarkAsync(Guid owner, Guid account, IReadOnlyList<(string Folder, string Id)> unread, IReadOnlyList<string> copyFolders)
    {
        var marked = new HashSet<string>(StringComparer.Ordinal);
        List<(string Folder, string Id)> wanted = [];
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            wait.CancelAfter(LongestWait);
            using var held = await round.HoldAsync(account, unread.Select(m => m.Folder).Concat(copyFolders), wait.Token);
            wanted = [.. unread.Where(m => _waiting.TryRemove((account, m.Id), out _))];
            if (wanted.Count == 0) return;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(limits.Mark);
                await using var server = await sessions.OpenAsync(owner, account, limit.Token);
                if (server is null) return;
                foreach (var folder in wanted.GroupBy(m => m.Folder))
                    marked.UnionWith((await Organizer.SetFlagsByIdAsync(server, folder.Key, [.. folder.Select(m => m.Id)], true, null, limit.Token)).Keys);
            }
            catch (Exception e) when (!_stop.IsCancellationRequested) { Note(account, e); }
            var failed = wanted.Select(m => m.Id).Where(id => !marked.Contains(id)).ToArray();
            if (marked.Count > 0) await db.ExecAsync(Organizer.SeenSql, _stop.Token, owner, account, marked.ToArray(), true);
            if (failed.Length > 0) await UndoAsync(owner, account, failed);
        }
        catch (Exception e) when (!_stop.IsCancellationRequested)
        {
            Note(account, e);
            // the folder could not be held: nothing was marked
            var ids = unread.Select(m => m.Id).Where(id => _waiting.TryRemove((account, id), out _)).ToArray();
            if (ids.Length > 0) await UndoAsync(owner, account, ids);
        }
        catch (OperationCanceledException) { /* the app stops */ }
    }

    private async Task UndoAsync(Guid owner, Guid account, string[] ids)
    {
        try
        {
            await db.ExecAsync(Organizer.SeenSql, _stop.Token, owner, account, ids, false);
            memory.MarkSeen(owner, account, ids, false);
        }
        catch (Exception e) when (!_stop.IsCancellationRequested) { Note(account, e); }
    }

    private void Note(Guid account, Exception e) =>
        log.LogWarning("Marking mail of account {Account} as read failed: {Code}", account, e is MailServerException m ? m.Code : e.GetType().Name);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await DrainedAsync(); }
        catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
