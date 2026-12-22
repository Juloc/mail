using Mail.Data.Mailbox;

namespace Mail.Tests.Fakes;

/// <summary>An in-memory mailbox with made-up mail, for every test that does not test the real server. It records what was sent, moved and flagged.</summary>
public sealed class FakeMailServer : IMailServer
{
    public List<MailFolder> Folders { get; } =
    [
        new("INBOX", "Posteingang", "inbox", 0, Validity: 7), new("[Gmail]/Drafts", "Entwürfe", "drafts", 0), new("[Gmail]/Sent Mail", "Gesendet", "sent", 0),
        new("[Gmail]/Trash", "Papierkorb", "trash", 0), new("[Gmail]/All Mail", "Alle Nachrichten", "all", 0), new("Familie", "Familie", "label", 0),
    ];
    public List<MailHeader> Mails { get; } = [];
    /// <summary>What Gmail's tab "Werbung" holds: a search for <c>category:promotions</c> answers with these (the same headers as in <see cref="Mails"/> when a mail is in both). Every query is written down in <see cref="Searches"/>.</summary>
    public List<MailHeader> Promotions { get; } = [];
    public List<string> Searches { get; } = [];
    public Dictionary<(string Folder, uint Uid), MailBody> Bodies { get; } = [];
    public List<OutgoingMail> Sent { get; } = [];
    public List<OutgoingMail> Drafts { get; } = [];
    public List<(string Folder, uint Uid, string Target)> Moves { get; } = [];
    /// <summary>When set, a move also puts the mail into the target folder under a new UID (as the real server does), so a test can find it there and move it back.</summary>
    public bool PlaceMoves { get; set; }
    public bool Disposed { get; private set; }
    /// <summary>Folders whose header requests fail with a mail server fault, for a test of a round that goes on.</summary>
    public HashSet<string> FailingFolders { get; } = [];
    /// <summary>Folders whose header requests the server refuses (IMAP NO: code mail.imap_command); <see cref="HeaderRequests"/> counts every request per folder.</summary>
    public HashSet<string> RefusedFolders { get; } = [];
    public Dictionary<string, int> HeaderRequests { get; } = [];
    /// <summary>Folders whose header request kills the connection with a protocol error; until <see cref="Reconnect"/> every request then fails as "not connected" (what the real server does).</summary>
    public HashSet<string> ConnectionKillers { get; } = [];
    public bool Dead { get; private set; }
    public int Reconnects { get; private set; }
    public void Reconnect() { Dead = false; Reconnects++; }

    private int _added;

    // ---- waiting for changes: RaiseChange wakes the wait, DropConnection fails it ----
    private readonly SemaphoreSlim _news = new(0);
    private volatile bool _drop;
    private int _waiting;
    /// <summary>A server without IDLE.</summary>
    public bool NoIdle { get; set; }
    /// <summary>Every wait fails like a lost connection (IDLE that keeps breaking).</summary>
    public bool BreakWaits { get; set; }
    /// <summary>The clock the end of a wait goes by.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;
    /// <summary>How many waits are open now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    public void RaiseChange() => _news.Release();

    public void DropConnection() { _drop = true; _news.Release(); }

    public async Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct)
    {
        if (NoIdle) throw new MailServerException("mail.idle_unsupported", "The mail server cannot tell about changes.");
        if (BreakWaits) throw Lost();
        using var over = new CancellationTokenSource(max, Clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, over.Token);
        Interlocked.Increment(ref _waiting);
        try
        {
            await _news.WaitAsync(either.Token);
            while (_news.Wait(0)) { }
            if (!_drop) return true;
            _drop = false;
            throw Lost();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        finally { Interlocked.Decrement(ref _waiting); }

        static MailServerException Lost() => new("mail.unreachable", "The mail server could not be reached.", new IOException("gone"));
    }

    /// <summary>A server that offers no mail ids (neither Gmail's nor EMAILID): heads carry none and <see cref="FindAsync"/> finds nothing.</summary>
    public bool NoIds { get; set; }

    public MailHeader Add(string folder, string from, string subject, string text, bool seen = false, bool starred = false, DateTimeOffset? date = null)
    {
        var uid = (uint)(Mails.Count(m => m.FolderId == folder) + 1);
        var n = ++_added;                                                   // a mail id is never given twice, also after mails left
        var h = new MailHeader(folder, uid, NoIds ? "" : $"g{n}", $"t{n}", from, subject, date ?? DateTimeOffset.UnixEpoch.AddDays(20000 + Mails.Count),
            text.Length > 200 ? text[..200] : text, seen, starred, false, text.Length);
        Mails.Add(h);
        Bodies[(folder, uid)] = new MailBody(h, ["max@example.com"], [], text, null, []);
        return h;
    }

    /// <summary>What a new UIDVALIDITY does: the same mails of the folder get other numbers (here the order turned round), so a remembered UID names another mail.</summary>
    public void Renumber(string folder)
    {
        var all = Mails.Where(m => m.FolderId == folder).ToList();
        var uids = all.Select(m => m.Uid).Reverse().ToList();
        var bodies = all.Select(m => Bodies.GetValueOrDefault((folder, m.Uid))).ToList();          // a mail that was moved here has none
        var places = all.Select(m => Mails.IndexOf(m)).ToList();
        for (var i = 0; i < all.Count; i++)
        {
            var now = all[i] with { Uid = uids[i] };
            Mails[places[i]] = now;
            if (bodies[i] is { } body) Bodies[(folder, now.Uid)] = body with { Header = now };
        }
        var at = Folders.FindIndex(f => f.Id == folder);
        if (at >= 0) Folders[at] = Folders[at] with { Validity = Folders[at].Validity + 1 };
    }

    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MailFolder>>(Folders);

    private Task<IReadOnlyList<MailHeader>> Run(string folderId, Func<IReadOnlyList<MailHeader>> work) { FailIfTold(folderId); return Task.FromResult(work()); }

    private void FailIfTold(string folderId)
    {
        HeaderRequests[folderId] = HeaderRequests.GetValueOrDefault(folderId) + 1;
        if (Dead) throw new MailServerException("mail.unreachable", "The mail server could not be reached.", new MailKit.ServiceNotConnectedException("not connected"));
        if (ConnectionKillers.Contains(folderId)) { Dead = true; throw new MailServerException("mail.imap_protocol", "The mail server sent an answer that could not be understood.", new MailKit.Net.Imap.ImapProtocolException("garbled")); }
        if (RefusedFolders.Contains(folderId)) throw new MailServerException("mail.imap_command", "The mail server refused a command.", new InvalidOperationException("NO secret words of the server"));
        if (FailingFolders.Contains(folderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.", new InvalidOperationException("secret words of the server")); }

    public Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct) =>
        Run(folderId, () => Mails.Where(m => m.FolderId == folderId && m.Uid > sinceUid).OrderBy(m => m.Uid).Take(max).ToList());

    public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct) =>
        Run(folderId, () => Mails.Where(m => m.FolderId == folderId && m.Uid < beforeUid).OrderByDescending(m => m.Uid).Take(max).OrderBy(m => m.Uid).ToList());

    public Task<IReadOnlyDictionary<string, uint>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, uint>>(Mails.Where(m => m.FolderId == folderId && m.GmailId.Length > 0 && gmailIds.Contains(m.GmailId)).ToDictionary(m => m.GmailId, m => m.Uid));

    public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct)
    {
        Searches.Add(query);
        if (query.StartsWith("category:promotions", StringComparison.Ordinal)) return Task.FromResult<IReadOnlyList<MailHeader>>(Promotions.Take(max).ToList());
        return Task.FromResult<IReadOnlyList<MailHeader>>(Mails.Where(m => m.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) || m.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(max).ToList());
    }

    public Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct)
    {
        var body = Bodies[(folderId, uid)];
        if (markSeen) Replace(folderId, uid, h => h with { Seen = true });
        return Task.FromResult(body with { Header = Mails.Single(m => m.FolderId == folderId && m.Uid == uid) });
    }

    public Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));

    public Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct)
    {
        FailWrite(folderId);
        if (FailingTargets.Contains(targetFolderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        foreach (var uid in uids)
        {
            Moves.Add((folderId, uid, targetFolderId));
            var moved = Mails.FirstOrDefault(m => m.FolderId == folderId && m.Uid == uid);
            Mails.RemoveAll(m => m.FolderId == folderId && m.Uid == uid);
            if (PlaceMoves && moved is not null) Mails.Add(moved with { FolderId = targetFolderId, Uid = Mails.Where(m => m.FolderId == targetFolderId).Select(m => m.Uid).DefaultIfEmpty(0u).Max() + 1 });
        }
        LoseAnswer();
        return Task.CompletedTask;
    }

    /// <summary>When set, every move, flag change and delete fails with a server fault (the cache must then stay as it was).</summary>
    public bool FailWrites { get; set; }
    /// <summary>Folders whose writes fail like with <see cref="FailWrites"/>, so one folder of a call can fail and another not.</summary>
    public HashSet<string> FailingWrites { get; } = [];
    /// <summary>Folders a move cannot go into (it fails and nothing moves), so one target of a call can fail and another not.</summary>
    public HashSet<string> FailingTargets { get; } = [];
    /// <summary>When set, a move or delete does its work and then fails: the server did it, but its answer was lost.</summary>
    public bool LoseAnswers { get; set; }

    private void FailWrite(string folder)
    {
        if (FailWrites || FailingWrites.Contains(folder)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
    }

    private void LoseAnswer()
    {
        if (LoseAnswers) throw new MailServerException("mail.unreachable", "The mail server could not be reached.");
    }
    public List<(string Folder, uint Uid)> Deleted { get; } = [];
    public List<(string Folder, uint Uid, bool? Seen, bool? Starred)> FlagChanges { get; } = [];

    public Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        FailWrite(folderId);
        foreach (var uid in uids) { Deleted.Add((folderId, uid)); Mails.RemoveAll(m => m.FolderId == folderId && m.Uid == uid); }
        LoseAnswer();
        return Task.CompletedTask;
    }

    public Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct)
    {
        FailWrite(folderId);
        foreach (var uid in uids) FlagChanges.Add((folderId, uid, seen, starred));
        foreach (var uid in uids) Replace(folderId, uid, h => h with { Seen = seen ?? h.Seen, Starred = starred ?? h.Starred });
        return Task.CompletedTask;
    }

    public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) { Drafts.Add(mail); return Task.FromResult((uint)Drafts.Count); }

    public Task SendAsync(OutgoingMail mail, CancellationToken ct) { Sent.Add(mail); return Task.CompletedTask; }

    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

    void Replace(string folder, uint uid, Func<MailHeader, MailHeader> change)
    {
        var i = Mails.FindIndex(m => m.FolderId == folder && m.Uid == uid);
        if (i >= 0) Mails[i] = change(Mails[i]);
    }
}

/// <summary>Hands out a <see cref="FakeMailServer"/> for every connected account (the shared one unless a test gives another); null for an account that is not connected or is not the asker's.</summary>
public sealed class FakeMailServerFactory(FakeMailServer server) : IMailServerFactory
{
    public Dictionary<Guid, (Guid Owner, FakeMailServer Server)> Accounts { get; } = [];

    public void Connect(Guid owner, Guid account, FakeMailServer? own = null) => Accounts[account] = (owner, own ?? server);

    public Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        Task.FromResult<IMailServer?>(Accounts.TryGetValue(accountId, out var a) && a.Owner == ownerId ? new Shared(a.Server) : null);

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AccountRef>>([.. Accounts.Select(a => new AccountRef(a.Value.Owner, a.Key))]);

    /// <summary>Keeps the shared fake alive when a caller disposes its handle.</summary>
    sealed class Shared(FakeMailServer s) : IMailServer
    {
        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => s.FoldersAsync(ct);
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string f, uint since, int max, CancellationToken ct) => s.HeadersAsync(f, since, max, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string f, uint before, int max, CancellationToken ct) => s.HeadersBeforeAsync(f, before, max, ct);
        public Task<IReadOnlyDictionary<string, uint>> FindAsync(string f, IReadOnlyList<string> ids, CancellationToken ct) => s.FindAsync(f, ids, ct);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string q, int max, CancellationToken ct) => s.SearchAsync(q, max, ct);
        public Task<MailBody> BodyAsync(string f, uint uid, bool markSeen, CancellationToken ct) => s.BodyAsync(f, uid, markSeen, ct);
        public Task<Stream> AttachmentAsync(string f, uint uid, string part, CancellationToken ct) => s.AttachmentAsync(f, uid, part, ct);
        public Task MoveAsync(string f, IReadOnlyList<uint> uids, string target, CancellationToken ct) => s.MoveAsync(f, uids, target, ct);
        public Task SetFlagsAsync(string f, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => s.SetFlagsAsync(f, uids, seen, starred, ct);
        public Task<uint> SaveDraftAsync(OutgoingMail m, CancellationToken ct) => s.SaveDraftAsync(m, ct);
        public Task DeleteAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => s.DeleteAsync(f, uids, ct);
        public Task SendAsync(OutgoingMail m, CancellationToken ct) => s.SendAsync(m, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
