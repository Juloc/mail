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
///
/// Once <see cref="Keep"/> is called (at the start of the app) every connected account has ONE signed-in connection all the time, so the first opening of the day is as fast as the others: that one never closes for being idle
/// (only the second one does), and one found lost is replaced by the next look (every minute). A failed sign-in is tried again after a pause that grows (1 minute doubling to 30; a refused password or a switched-off
/// IMAP 15 minutes doubling to 6 hours), and a refused one is not asked again for a minute by a person's click either. A change of the mailbox forgets all of that.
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
    private static readonly TimeSpan SignInLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(30), LongestRefused = TimeSpan.FromHours(6);
    private static readonly TimeSpan RefusedHold = TimeSpan.FromMinutes(1);      // a refused sign-in is not repeated for a click within this time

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
        public int Failures;                                  // failed sign-ins in a row
        public DateTimeOffset NextTry, RefusedUntil;          // when the keeper tries again; until when a click is answered with the refusal
        public string? Refused;                               // the code of a refused sign-in
    }

    private readonly Dictionary<(Guid Owner, Guid Account), Slot> _slots = [];
    private readonly Lock _gate = new();
    private readonly IMailServerFactory _factory;
    private readonly AccountStore? _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<MailSessions> _log;
    private readonly ITimer _sweep;
    private bool _closed, _keeping;

    public MailSessions(IMailServerFactory factory, AccountStore? store, TimeProvider clock, ILogger<MailSessions> log)
    {
        (_factory, _store, _clock, _log) = (factory, store, clock, log);
        if (store is not null) store.Changed += Drop;
        _sweep = clock.CreateTimer(_ => _ = SweepAsync(), null, SweepEvery, SweepEvery);
    }

    /// <summary>From now on every connected account keeps one ready connection; the first ones are made at once, beside the start.</summary>
    public void Keep()
    {
        _keeping = true;
        _ = Task.Run(KeepAsync);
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
            if (slot.Account is { } was && (sealedAccount is null || was.Address != sealedAccount.Account.Address || !was.SameSignIn(sealedAccount.Account) || was.ImapHost != sealedAccount.Account.ImapHost
                || was.ImapPort != sealedAccount.Account.ImapPort || was.Folders != sealedAccount.Account.Folders || !slot.Secret.AsSpan().SequenceEqual(sealedAccount.Secret)))
                Empty(slot);
            (slot.Account, slot.Secret) = (sealedAccount?.Account, sealedAccount?.Secret ?? []);
        }
        if (_store is not null && sealedAccount is null) return null;
        lock (_gate)
            if (slot.Refused is { } code && _clock.GetUtcNow() < slot.RefusedUntil) throw new MailServerException(code, "The mail server did not accept the sign-in a moment ago.");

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
        IMailServer? server;
        try { server = await _factory.OpenAsync(owner, account, ct); }
        catch (MailServerException e)
        {
            lock (_gate) Failed(slot, e.Code, generation);
            throw;
        }
        if (server is null) return null;
        lock (_gate) if (generation == slot.Generation) (slot.Failures, slot.Refused, slot.NextTry) = (0, null, default);
        (server as IPooledServer)?.ForgetPassword();
        var now = _clock.GetUtcNow();
        return new Session { Server = server, Generation = generation, Used = now, Talked = now, Folders = now };
    }

    private static bool IsRefusal(string code) => code is "mail.auth_failed" or "mail.imap_disabled" or "mail.secret_unreadable";

    // under _gate
    private void Failed(Slot slot, string code, int generation)
    {
        if (generation != slot.Generation) return;          // the mailbox was changed while it was asked
        var now = _clock.GetUtcNow();
        slot.Failures = Math.Min(slot.Failures + 1, 20);
        var refused = IsRefusal(code);
        var pause = TimeSpan.FromTicks((refused ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(1)).Ticks << Math.Min(slot.Failures - 1, 10));
        var longest = refused ? LongestRefused : LongestPause;
        slot.NextTry = now + (pause < longest ? pause : longest);
        (slot.Refused, slot.RefusedUntil) = refused ? (code, now + RefusedHold) : (null, default);
    }

    /// <summary>One look of the keeper: every connected account without a connection gets one, unless it is in its pause; connections of accounts that are gone are closed. The accounts are asked at the same time.</summary>
    public async Task KeepAsync()
    {
        if (_closed) return;
        try
        {
            using var limit = new CancellationTokenSource(SignInLimit);
            var accounts = await _factory.ConnectedAccountsAsync(limit.Token);
            var wanted = accounts.Select(a => (a.OwnerId, a.AccountId)).ToHashSet();
            lock (_gate)
                foreach (var (key, slot) in _slots)
                    if (!wanted.Contains(key)) Empty(slot);
            await Task.WhenAll(accounts.Select(a => KeepOneAsync(a.OwnerId, a.AccountId, limit.Token)));
        }
        catch (Exception e) { _log.LogInformation("The kept connections could not be looked at: {Kind}", e.GetType().Name); }
    }

    private async Task KeepOneAsync(Guid owner, Guid account, CancellationToken ct, bool again = true)
    {
        var changed = false;          // the mailbox was changed while this one signed in: what it made is of no use, and the look the change asked for found the place taken
        try
        {
            var sealedAccount = _store is null ? null : await _store.GetSealedAsync(owner, account, ct);
            if (_store is not null && sealedAccount is null) return;
            Slot slot;
            lock (_gate)
            {
                if (!_slots.TryGetValue((owner, account), out slot!)) _slots[(owner, account)] = slot = new Slot();
                if (slot.Account is null) (slot.Account, slot.Secret) = (sealedAccount?.Account, sealedAccount?.Secret ?? []);
                // one that waits or is lent is enough
                if (slot.Waiting.Count > 0 || slot.Free.CurrentCount < PerAccount || _clock.GetUtcNow() < slot.NextTry || !slot.Free.Wait(0)) return;
            }
            try
            {
                if (await NewAsync(slot, owner, account, ct) is not { } session) return;
                if (session.Server is IPooledServer server) await server.PrepareAsync(ct);
                var keep = false;
                lock (_gate)
                    if (!_closed && session.Generation == slot.Generation) { slot.Waiting.Insert(0, session); keep = true; }
                if (!keep) { changed = session.Generation != slot.Generation; await CloseAsync(session.Server); }
            }
            finally { slot.Free.Release(); }
        }
        catch (Exception e)
        {
            _log.LogInformation("No connection to keep for account {Account}: {Code}", account, e is MailServerException m ? m.Code : e.GetType().Name);
            lock (_gate) changed = _slots.TryGetValue((owner, account), out var now) && now.Failures == 0;          // a failure that was not counted: it was of the mailbox as it was before
        }
        if (changed && again && !_closed) await KeepOneAsync(owner, account, ct, again: false);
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
                if (key.Account == account) { Empty(slot); slot.Account = null; slot.Secret = []; }
        if (_keeping && !_closed) _ = Task.Run(KeepAsync);          // an added or changed mailbox gets its connection at once
    }

    // under _gate
    private void Empty(Slot slot)
    {
        slot.Generation++;
        (slot.Failures, slot.Refused, slot.NextTry) = (0, null, default);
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
                    if (now - s.Used >= Idle && (!_keeping || slot.Waiting.Count + PerAccount - slot.Free.CurrentCount > 1)) { slot.Waiting.Remove(s); _ = CloseAsync(s.Server); }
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
        if (_keeping) await KeepAsync();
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
        public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct) => Ask(s => s.FindAsync(folderId, gmailIds, ct), ct);
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) => Ask(s => s.ReadThreadAsync(mails, ct), ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) => Ask(s => s.ThreadMembersAsync(threadId, ct), ct);
        public bool IsGmail => Inner.IsGmail;
        public Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct) => Ask(s => s.FileAsync(mail, partId, ct), ct);
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => Ask(s => s.RolesAsync(ct), ct);
        public Task<FolderMarks> MarksAsync(string folderId, CancellationToken ct) => Ask(s => s.MarksAsync(folderId, ct), ct);
        public Task<FolderHits> UnsubscribableAsync(string folderId, uint fromUid, uint toUid, CancellationToken ct) => Ask(s => s.UnsubscribableAsync(folderId, fromUid, toUid, ct), ct);
        public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => Ask(s => s.CreateFolderAsync(name, ct), ct, again: false);
        public Task<ListHeaders> ListHeadersAsync(string folderId, uint uid, CancellationToken ct) => Ask(s => s.ListHeadersAsync(folderId, uid, ct), ct);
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
        public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => Ask(async s => { await s.KeepSentAsync(mail, ct); return true; }, ct, again: false);
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => Ask(s => s.WasSentAsync(messageId, ct), ct);
        public Task<MailFolder?> InboxAsync(CancellationToken ct) => Ask(s => s.InboxAsync(ct), ct);
        public Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) => Ask(s => s.WaitForChangeAsync(folderId, max, ct), ct);
    }
}
