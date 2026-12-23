using Microsoft.Extensions.Logging;

namespace Mail.Data.Mailbox;

/// <summary>A connection that says how many questions it has asked since it was lent.</summary>
public interface ICountsQuestions
{
    int Questions { get; }
}

/// <summary>
/// Signed-in connections kept ready for what a person waits for (opening a mail, its files, organizing, searching), so no page signs in anew. At most <see cref="PerAccount"/> per account, never lent to two requests at once.
/// <see cref="OpenAsync"/> checks at every lease that the account still belongs to this person and has the same address, server and password; a removed or changed mailbox loses its connections at once. A kept connection forgets
/// the password (it cannot send), is asked a cheap question every few minutes, is closed after <see cref="Idle"/> without use, and one found broken by a read is replaced once without the caller noticing. The sync, the inbox
/// watcher and the outbox open their own connections through <see cref="IMailServerFactory"/>.
/// </summary>
public sealed class MailSessions : IAsyncDisposable
{
    public const int PerAccount = 2;
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(4);             // then a kept connection is asked something
    private static readonly TimeSpan CheckAfter = TimeSpan.FromMinutes(5);        // a connection silent longer than this is asked before it is lent
    private static readonly TimeSpan FolderAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(3);

    private sealed class Session
    {
        public required IMailServer Server;
        public required int Generation;
        public DateTimeOffset Used, Talked, Folders;
    }

    private sealed class Slot
    {
        public readonly SemaphoreSlim Free = new(PerAccount, PerAccount);
        public readonly List<Session> Waiting = [];          // ready and not lent; under _gate
        public int Generation;                               // a change of the mailbox raises it: what is older is closed
        public MailAccount? Account;
        public byte[] Secret = [];
    }

    private readonly Dictionary<(Guid Owner, Guid Account), Slot> _slots = [];
    private readonly Lock _gate = new();
    private readonly IMailServerFactory _factory;
    private readonly AccountStore? _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<MailSessions> _log;
    private readonly ITimer _sweep;
    private bool _closed;

    public MailSessions(IMailServerFactory factory, AccountStore? store, TimeProvider clock, ILogger<MailSessions> log)
    {
        (_factory, _store, _clock, _log) = (factory, store, clock, log);
        if (store is not null) store.Changed += Drop;
        _sweep = clock.CreateTimer(_ => _ = SweepAsync(), null, SweepEvery, SweepEvery);
    }

    /// <summary>How many connections wait ready for this person's account.</summary>
    public int Ready(Guid owner, Guid account)
    {
        lock (_gate) return _slots.TryGetValue((owner, account), out var slot) ? slot.Waiting.Count : 0;
    }

    /// <summary>Whether a lent connection is one to a real server (a test may put a stand-in behind the factory).</summary>
    public bool IsReal(IMailServer lent) => lent is Lent { Inner: IPooledServer };

    /// <summary>A connection to one account of the person for one piece of work; dispose it to hand it back. Null when the person has no such account.</summary>
    public async Task<IMailServer?> OpenAsync(Guid owner, Guid account, CancellationToken ct)
    {
        var sealedAccount = _store is null ? null : await _store.GetSealedAsync(owner, account, ct);
        Slot slot;
        lock (_gate)
        {
            if (!_slots.TryGetValue((owner, account), out slot!)) _slots[(owner, account)] = slot = new Slot();
            // removed, moved to another address or server, or given another password: what was signed in before is of no use
            if (slot.Account is { } was && (sealedAccount is null || was.Address != sealedAccount.Account.Address || was.ImapHost != sealedAccount.Account.ImapHost
                || was.ImapPort != sealedAccount.Account.ImapPort || !slot.Secret.AsSpan().SequenceEqual(sealedAccount.Secret)))
                Empty(slot);
            (slot.Account, slot.Secret) = (sealedAccount?.Account, sealedAccount?.Secret ?? []);
        }
        if (_store is not null && sealedAccount is null) return null;

        await slot.Free.WaitAsync(ct);
        try
        {
            while (true)
            {
                Session? session;
                lock (_gate)
                {
                    session = slot.Waiting.Count > 0 ? slot.Waiting[^1] : null;
                    if (session is not null) slot.Waiting.RemoveAt(slot.Waiting.Count - 1);
                }
                if (session is null)
                {
                    session = await NewAsync(slot, owner, account, ct);
                    if (session is null) { slot.Free.Release(); return null; }
                    return new Lent(this, slot, session, owner, account, fresh: true);
                }
                if (await ReadyAsync(session, ct)) return new Lent(this, slot, session, owner, account, fresh: false);
                await CloseAsync(session.Server);
            }
        }
        catch
        {
            slot.Free.Release();
            throw;
        }
    }

    private async Task<Session?> NewAsync(Slot slot, Guid owner, Guid account, CancellationToken ct)
    {
        int generation;
        lock (_gate) generation = slot.Generation;
        if (await _factory.OpenAsync(owner, account, ct) is not { } server) return null;
        (server as IPooledServer)?.ForgetPassword();
        var now = _clock.GetUtcNow();
        return new Session { Server = server, Generation = generation, Used = now, Talked = now, Folders = now };
    }

    private async Task<bool> ReadyAsync(Session s, CancellationToken ct)
    {
        if (s.Server is not IPooledServer server) return true;
        if (!server.Usable) return false;
        var now = _clock.GetUtcNow();
        if (now - s.Folders > FolderAge) { server.ForgetFolders(); s.Folders = now; }
        if (now - s.Talked <= CheckAfter) return true;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(CheckLimit);
            await server.NoopAsync(limit.Token);
            s.Talked = now;
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private void Return(Slot slot, Session session, bool broken)
    {
        var keep = false;
        lock (_gate)
        {
            if (!broken && !_closed && session.Generation == slot.Generation && session.Server is not IPooledServer { Usable: false })
            {
                session.Used = session.Talked = _clock.GetUtcNow();
                slot.Waiting.Add(session);
                keep = true;
            }
        }
        if (!keep) _ = CloseAsync(session.Server);
        slot.Free.Release();
    }

    /// <summary>The mailbox was added, changed or removed: every connection to it is closed, also one that is lent right now (when it comes back).</summary>
    public void Drop(Guid account)
    {
        lock (_gate)
            foreach (var (key, slot) in _slots)
                if (key.Account == account) Empty(slot);
    }

    // under _gate
    private void Empty(Slot slot)
    {
        slot.Generation++;
        foreach (var s in slot.Waiting) _ = CloseAsync(s.Server);
        slot.Waiting.Clear();
    }

    private async Task SweepAsync()
    {
        var now = _clock.GetUtcNow();
        var ask = new List<(Slot Slot, Session Session)>();
        lock (_gate)
            foreach (var slot in _slots.Values)
                foreach (var s in slot.Waiting.ToList())
                {
                    if (now - s.Used >= Idle) { slot.Waiting.Remove(s); _ = CloseAsync(s.Server); }
                    // asked with its place taken, so it is never lent while it answers
                    else if (now - s.Talked >= Quiet && s.Server is IPooledServer && slot.Free.Wait(0)) { slot.Waiting.Remove(s); ask.Add((slot, s)); }
                }
        foreach (var (slot, session) in ask)
        {
            var alive = false;
            try
            {
                using var limit = new CancellationTokenSource(CheckLimit);
                await ((IPooledServer)session.Server).NoopAsync(limit.Token);
                alive = true;
            }
            catch (Exception e) { _log.LogInformation("A kept connection did not answer and is closed: {Kind}", e.GetType().Name); }
            lock (_gate)
            {
                if (alive && !_closed && session.Generation == slot.Generation) { session.Talked = _clock.GetUtcNow(); slot.Waiting.Add(session); }
                else _ = CloseAsync(session.Server);
            }
            slot.Free.Release();
        }
    }

    private static async Task CloseAsync(IMailServer server)
    {
        try { await server.DisposeAsync(); }
        catch (Exception) { /* it is gone either way */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not null) _store.Changed -= Drop;
        _sweep.Dispose();
        List<Session> all;
        lock (_gate)
        {
            _closed = true;
            all = [.. _slots.Values.SelectMany(s => s.Waiting)];
            foreach (var s in _slots.Values) s.Waiting.Clear();
        }
        foreach (var s in all) await CloseAsync(s.Server);
    }

    /// <summary>A lent connection: every call goes to the kept one; a connection found dead is replaced once and a read asked again.</summary>
    private sealed class Lent(MailSessions pool, Slot slot, Session session, Guid owner, Guid account, bool fresh) : IMailServer, ICountsQuestions
    {
        private Session _s = session;
        private int _before = fresh ? 0 : (session.Server as IPooledServer)?.Questions ?? 0, _earlier;
        private bool _replaced, _broken, _done;

        public IMailServer Inner => _s.Server;

        public int Questions => _earlier + ((_s.Server as IPooledServer)?.Questions ?? 0) - _before;

        private async Task<T> Ask<T>(Func<IMailServer, Task<T>> call, CancellationToken ct, bool again = true)
        {
            try
            {
                try { return await call(_s.Server); }
                catch (MailServerException e) when (IsDead(e))
                {
                    _broken = true;
                    if (!again || _replaced) throw;
                    _replaced = true;
                    _earlier = Questions;
                    _before = 0;
                    var fresh = await pool.NewAsync(slot, owner, account, ct);
                    if (fresh is null) throw;
                    _ = CloseAsync(_s.Server);
                    (_s, _broken) = (fresh, false);
                    return await call(_s.Server);
                }
            }
            catch (MailServerException e) when (IsDead(e)) { _broken = true; throw; }
            catch (OperationCanceledException) { _broken = true; throw; }          // cut off in the middle of a command
        }

        private Task Ask(Func<IMailServer, Task> call, CancellationToken ct, bool again = true) => Ask<object?>(async s => { await call(s); return null; }, ct, again);

        private static bool IsDead(MailServerException e) => e.Code is "mail.unreachable" or "mail.imap_protocol";

        public ValueTask DisposeAsync()
        {
            if (_done) return ValueTask.CompletedTask;
            _done = true;
            pool.Return(slot, _s, _broken);
            return ValueTask.CompletedTask;
        }

        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => Ask(s => s.FoldersAsync(ct), ct);
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct) => Ask(s => s.HeadersAsync(folderId, sinceUid, max, ct), ct);
        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Ask(s => s.ArrivalsAsync(folderId, uids, ct), ct);
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct) => Ask(s => s.HeadersBeforeAsync(folderId, beforeUid, max, ct), ct);
        public Task<IReadOnlyDictionary<string, uint>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct) => Ask(s => s.FindAsync(folderId, gmailIds, ct), ct);
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) => Ask(s => s.ReadThreadAsync(mails, ct), ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) => Ask(s => s.ThreadMembersAsync(threadId, ct), ct);
        public Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct) => Ask(s => s.FileAsync(mail, partId, ct), ct);
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => Ask(s => s.RolesAsync(ct), ct);
        public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Ask(s => s.HeadersOfAsync(folderId, uids, ct), ct);
        public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Ask(s => s.LabelsAsync(folderId, uids, ct), ct);
        public Task AddLabelsAsync(string folderId, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => Ask(s => s.AddLabelsAsync(folderId, uids, labels, ct), ct, again: false);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null) => Ask(s => s.SearchAsync(query, max, ct, days), ct);
        public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => Ask(s => s.SearchHitsAsync(query, max, filter, ct), ct);
        public Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct) => Ask(s => s.BodyAsync(folderId, uid, markSeen, ct), ct);
        public Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct) => Ask(s => s.AttachmentAsync(folderId, uid, partId, ct), ct);
        // a draft must not go twice, and a change whose answer was lost is for its own step to look up (DECISIONS 36): none of the changes is asked again
        public Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct) => Ask(s => s.MoveAsync(folderId, uids, targetFolderId, ct), ct, again: false);
        public Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => Ask(s => s.SetFlagsAsync(folderId, uids, seen, starred, ct), ct, again: false);
        public Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Ask(s => s.DeleteAsync(folderId, uids, ct), ct, again: false);
        public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) => Ask(s => s.SaveDraftAsync(mail, ct), ct, again: false);
        public Task SendAsync(OutgoingMail mail, CancellationToken ct) => throw new MailServerException("mail.failed", "A kept connection does not send.");
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => Ask(s => s.WasSentAsync(messageId, ct), ct);
        public Task<MailFolder?> InboxAsync(CancellationToken ct) => Ask(s => s.InboxAsync(ct), ct);
        public Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) => Ask(s => s.WaitForChangeAsync(folderId, max, ct), ct);
    }
}
