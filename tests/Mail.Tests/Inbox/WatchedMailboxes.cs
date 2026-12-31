using Mail.Data.Mailbox;
using Mail.Tests.Fakes;

namespace Mail.Tests.Inbox;

/// <summary>
/// Mailboxes for the tests of the inbox watcher: a fake server per account, every connection opened on it with what it asked, and whether it is closed. An account can refuse to open (<see cref="Box.Fail"/>),
/// never answer (<see cref="Box.Hang"/>) or hold its next header request (<see cref="Box.Hold"/>).
/// </summary>
internal sealed class WatchedMailboxes(FakeClock clock) : IMailServerFactory
{
    public sealed class Box(Guid owner, FakeClock clock)
    {
        public Guid Owner { get; } = owner;
        public FakeMailServer Server { get; } = new() { Clock = clock };
        public List<Connection> Connections { get; } = [];
        public int Tries;
        public volatile Exception? Fail;
        public volatile bool Hang;
        public TaskCompletionSource? Hold;
        public int Open { get { lock (Connections) return Connections.Count(c => !c.Closed); } }
        public int Opens { get { lock (Connections) return Connections.Count; } }
        /// <summary>How often the inbox was asked for on its own: one for every round of the watcher.</summary>
        public int Rounds { get { lock (Connections) return Connections.Sum(c => c.Asked("inbox")); } }
    }

    private readonly Dictionary<Guid, Box> _boxes = [];

    public Box Add(Guid owner, Guid account) { lock (_boxes) return _boxes[account] = new Box(owner, clock); }

    public void Remove(Guid account) { lock (_boxes) _boxes.Remove(account); }

    public async Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        Box? box;
        lock (_boxes) box = _boxes.GetValueOrDefault(accountId) is { } b && b.Owner == ownerId ? b : null;
        if (box is null) return null;
        Interlocked.Increment(ref box.Tries);
        if (box.Hang) await Task.Delay(Timeout.Infinite, ct);
        if (box.Fail is { } fail) throw fail;
        var connection = new Connection(box);
        lock (box.Connections) box.Connections.Add(connection);
        return connection;
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct)
    {
        lock (_boxes) return Task.FromResult<IReadOnlyList<AccountRef>>([.. _boxes.Select(b => new AccountRef(b.Value.Owner, b.Key))]);
    }

    public sealed class Connection(Box box) : IMailServer
    {
        private readonly List<string> _asked = [];
        private readonly FakeMailServer _s = box.Server;
        public volatile bool Closed;

        public int Asked(string what) { lock (_asked) return _asked.Count(a => a == what); }

        private void Note(string what) { lock (_asked) _asked.Add(what); }

        private async Task HoldAsync() { if (box.Hold is { } hold) await hold.Task; }

        public async Task<MailFolder?> InboxAsync(CancellationToken ct) { Note("inbox"); return (await _s.FoldersAsync(ct)).First(f => f.Role == "inbox"); }
        public Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) => _s.WaitForChangeAsync(folderId, max, ct);
        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) { Note("folders"); return _s.FoldersAsync(ct); }
        public async Task<IReadOnlyList<MailHeader>> HeadersAsync(string f, uint since, int max, CancellationToken ct) { Note("headers:" + f); await HoldAsync(); return await _s.HeadersAsync(f, since, max, ct); }
        public async Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string f, uint before, int max, CancellationToken ct) { Note("headers:" + f); await HoldAsync(); return await _s.HeadersBeforeAsync(f, before, max, ct); }
        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => _s.ArrivalsAsync(f, uids, ct);
        public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string f, IReadOnlyList<string> ids, CancellationToken ct) => _s.FindAsync(f, ids, ct);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string q, int max, CancellationToken ct, SearchDays? days = null) => _s.SearchAsync(q, max, ct, days);
        public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => SearchHits.Of(SearchAsync(query, max, ct, filter.Days));
        public Task<MailBody> BodyAsync(string f, uint uid, bool markSeen, CancellationToken ct) => _s.BodyAsync(f, uid, markSeen, ct);
        public Task<Stream> AttachmentAsync(string f, uint uid, string part, CancellationToken ct) => _s.AttachmentAsync(f, uid, part, ct);
        public Task MoveAsync(string f, IReadOnlyList<uint> uids, string target, CancellationToken ct) => _s.MoveAsync(f, uids, target, ct);
        public Task SetFlagsAsync(string f, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => _s.SetFlagsAsync(f, uids, seen, starred, ct);
        public Task DeleteAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => _s.DeleteAsync(f, uids, ct);
        public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) => _s.SaveDraftAsync(mail, ct);
        public Task SendAsync(OutgoingMail mail, CancellationToken ct) => _s.SendAsync(mail, ct);
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => _s.RolesAsync(ct);
        public Task<FolderMarks> MarksAsync(string f, CancellationToken ct) => _s.MarksAsync(f, ct);
        public Task<FolderHits> UnsubscribableAsync(string f, uint from, uint to, CancellationToken ct) => _s.UnsubscribableAsync(f, from, to, ct);
        public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => _s.CreateFolderAsync(name, ct);
        public Task<ListHeaders> ListHeadersAsync(string f, uint uid, CancellationToken ct) => _s.ListHeadersAsync(f, uid, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => _s.HeadersOfAsync(f, uids, ct);
        public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => _s.LabelsAsync(f, uids, ct);
        public Task AddLabelsAsync(string f, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => _s.AddLabelsAsync(f, uids, labels, ct);
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) => _s.ReadThreadAsync(mails, ct);
        public Task<MailFile?> FileAsync(ThreadRef mail, string part, CancellationToken ct) => _s.FileAsync(mail, part, ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) => _s.ThreadMembersAsync(threadId, ct);
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => _s.WasSentAsync(messageId, ct);
        public bool IsGmail => _s.IsGmail;
        public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => _s.KeepSentAsync(mail, ct);
        public ValueTask DisposeAsync() { Closed = true; return ValueTask.CompletedTask; }
    }
}
