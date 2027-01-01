using System.Diagnostics;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Reading;

/// <summary>A conversation as read for the page: which mails, their contents, which of them the person sent, and how many questions the mailbox was asked.</summary>
public sealed record ThreadRead(Picked Picked, IReadOnlyList<ThreadMail> Mails, HashSet<string> Sent, int Questions);

/// <summary>
/// Reads a conversation from memory and, for what memory does not hold, over one ready connection, in few questions. It runs under its own time limit, not the request's: when the page has stopped waiting for a slow Gmail,
/// the reading goes on and fills memory, so "try again" is immediate. Takes only what belongs to the person (Mail's copy was asked for by owner).
/// </summary>
public sealed class MailReader(NpgsqlDataSource db, MailSessions sessions, MailMemory memory, MailTexts texts) : IAsyncDisposable
{
    public static readonly TimeSpan LongestRead = TimeSpan.FromSeconds(45);

    private readonly CancellationTokenSource _stop = new();

    private sealed class Going(Task<ThreadRead?> read)
    {
        public Task<ThreadRead?> Read { get; } = read;
        public long Started { get; } = Stopwatch.GetTimestamp();
        public bool Told { get; set; }          // a page has said that it failed
    }

    private readonly Dictionary<(Guid Owner, Guid Account, string Id, bool All), Going> _going = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// The reading of this mail that still runs (a second press, the page's own part), else a new one; with how long ago it was started. A reading that failed is kept, so the part that asks after it gets its answer;
    /// once a page has said so (<see cref="Told"/>), the next press starts afresh.
    /// </summary>
    public (Task<ThreadRead?> Read, TimeSpan Age) Join(Guid owner, ConversationQuery q, CachedConversation cached)
    {
        var key = (owner, q.Account, q.Id, q.All);
        Going? going;
        lock (_gate)
        {
            foreach (var old in _going.Where(g => g.Value.Read.IsCompleted && Stopwatch.GetElapsedTime(g.Value.Started) > LongestRead * 3).Select(g => g.Key).ToList()) _going.Remove(old);
            if (_going.TryGetValue(key, out going) && !(q.Quick && going.Told)) return (going.Read, Stopwatch.GetElapsedTime(going.Started));
            _going[key] = going = new Going(StartAsync(owner, q, cached));
        }
        _ = going.Read.ContinueWith(t =>
        {
            lock (_gate)
                if (t.IsCompletedSuccessfully && _going.TryGetValue(key, out var now) && now.Read == t) _going.Remove(key);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return (going.Read, TimeSpan.Zero);
    }

    /// <summary>A page has said that this reading failed.</summary>
    public void Told(Guid owner, ConversationQuery q)
    {
        lock (_gate)
            if (_going.TryGetValue((owner, q.Account, q.Id, q.All), out var going) && going.Read.IsCompleted) going.Told = true;
    }

    public Task<ThreadRead?> StartAsync(Guid owner, ConversationQuery q, CachedConversation cached)
    {
        var read = Task.Run(async () =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            limit.CancelAfter(LongestRead);
            return await ReadAsync(owner, q, cached, limit.Token);
        });
        _ = read.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return read;
    }

    // null: no such account
    private async Task<ThreadRead?> ReadAsync(Guid owner, ConversationQuery q, CachedConversation cached, CancellationToken ct)
    {
        IMailServer? server = null;
        try
        {
            // a lease is taken only when memory does not hold it all, so opening again asks nothing
            async Task<IMailServer?> Server() => server ??= await sessions.OpenAsync(owner, q.Account, ct);

            var copies = cached.Copies;
            var sent = CachedMail.SentOf(copies);
            var mails = new List<ThreadMail>();
            Picked picked;
            if (copies.FirstOrDefault(x => x.GmailId == q.Id) is { } known)
            {
                if (await WholeAsync(Server, owner, q.Account, copies, known.ThreadId, ct) is not { } whole) return null;
                picked = Picked.From(whole, q.Id, q.All);
                if (!await TakeAsync(Server, owner, q.Account, picked.Refs, cached.Copies, mails, ct)) return null;
            }
            else
            {
                // a mail the copy does not hold (an old search hit): read it from all mail first, then what the copy knows of its conversation
                picked = Picked.From(copies, q.Id, q.All);
                if (!await TakeAsync(Server, owner, q.Account, [new ThreadRef("", 0, q.Id)], copies, mails, ct)) return null;
                if (mails.Count > 0 && mails[0].Header.ThreadId.Length > 0)
                {
                    var thread = mails[0].Header.ThreadId;
                    var mine = await CachedMail.ThreadAsync(db, owner, q.Account, thread, ct);
                    if (await WholeAsync(Server, owner, q.Account, mine, thread, ct) is not { } whole) return null;
                    sent.UnionWith(CachedMail.SentOf(whole));
                    if (whole.Count > 0)
                    {
                        var arrived = mails[0].Arrived ?? mails[0].Header.Date;
                        picked = Picked.From([.. whole.Where(x => x.FolderId.Length > 0 || x.GmailId != q.Id), new MailCopy("", 0, q.Id, thread, arrived, "", "")], q.Id, q.All);
                        if (!await TakeAsync(Server, owner, q.Account, [.. picked.Refs.Where(r => r.GmailId != q.Id)], mine, mails, ct)) return null;
                    }
                }
            }
            return new ThreadRead(picked, mails, sent, (server as ICountsQuestions)?.Questions ?? 0);
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
        }
    }

    /// <summary>Adds these mails: from memory with the state of Mail's copy, else read from the mailbox and remembered. False: there is no such account.</summary>
    private async Task<bool> TakeAsync(Func<Task<IMailServer?>> open, Guid owner, Guid account, IReadOnlyList<ThreadRef> refs, IReadOnlyList<MailCopy> copies, List<ThreadMail> into, CancellationToken ct)
    {
        var missing = new List<ThreadRef>();
        foreach (var r in refs)
            if (memory.Get(owner, account, r.GmailId) is { } kept) into.Add(WithState(kept, copies));
            else missing.Add(r);
        if (missing.Count == 0) return true;
        foreach (var kept in await texts.GetAsync(owner, account, [.. missing.Select(r => r.GmailId)], ct))
        {
            memory.Put(owner, account, kept);
            into.Add(WithState(kept, copies));
            missing.RemoveAll(r => r.GmailId == kept.Header.GmailId);
        }
        if (missing.Count == 0) return true;
        if (await open() is not { } server) return false;
        foreach (var mail in await server.ReadThreadAsync(missing, ct))
        {
            memory.Put(owner, account, mail);
            await texts.PutAsync(owner, account, mail, ct);
            into.Add(mail);
        }
        return true;
    }

    public static ThreadMail WithState(ThreadMail mail, IReadOnlyList<MailCopy> copies)
    {
        if (copies.Where(c => c.GmailId == mail.Header.GmailId && c.FolderId.Length > 0).OrderBy(c => CachedMail.Rank(c.Role)).FirstOrDefault() is not { } c) return mail;
        return mail with { Header = mail.Header with { FolderId = c.FolderId, Uid = c.Uid, Seen = c.Seen, Starred = c.Starred } };
    }

    /// <summary>
    /// What the copy knows of the conversation plus the mails only "all mail" holds (archived, without a label: the sync does not copy that folder), each with the time the server took it in: order, "newest" and the ten
    /// newest go by that, because the copy's date is the Date line a sender writes as they like. The server's answer is a help: without it the page shows what the copy knows.
    /// </summary>
    private async Task<IReadOnlyList<MailCopy>?> WholeAsync(Func<Task<IMailServer?>> open, Guid owner, Guid account, IReadOnlyList<MailCopy> copies, string threadId, CancellationToken ct)
    {
        if (threadId.Length == 0) return copies;
        var members = memory.Thread(owner, account, threadId);
        if (members is null)
        {
            if (await open() is not { } server) return null;
            members = await server.ThreadMembersAsync(threadId, ct);
            memory.PutThread(owner, account, threadId, members);          // also "nothing more": the next opening does not ask again
        }
        return Merge(copies, members, threadId);
    }

    /// <summary>The copies with the server's time of arrival, plus the mails of the conversation only the server knows.</summary>
    public static IReadOnlyList<MailCopy> Merge(IReadOnlyList<MailCopy> copies, IReadOnlyList<ThreadMember> members, string threadId)
    {
        var arrived = members.DistinctBy(m => m.GmailId).ToDictionary(m => m.GmailId, m => m.Date, StringComparer.Ordinal);
        var known = copies.Select(x => x.GmailId).ToHashSet(StringComparer.Ordinal);
        return [.. copies.Select(x => arrived.TryGetValue(x.GmailId, out var at) ? x with { Date = at } : x),
            .. arrived.Where(m => !known.Contains(m.Key)).Select(m => new MailCopy("", 0, m.Key, threadId, m.Value, "", ""))];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _stop.Dispose();
    }
}
