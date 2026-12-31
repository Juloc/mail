using Mail.Data.Mailbox;
using Mail.Tests.Fakes;

namespace Mail.Tests.Inbox;

/// <summary>
/// A mailbox of its own for every person (the shared fake of <see cref="FakeMailServerFactory"/> is one mailbox for all), and a record of what was asked of it: the header requests (folder, since UID) and the searches.
/// So a test can say that a round asked only for newer UIDs, that a search reached the server and whose server it reached.
/// </summary>
public sealed class PerPersonMailboxes : IMailServerFactory
{
    public Dictionary<Guid, (Guid Owner, FakeMailServer Server)> Servers { get; } = [];
    public List<(Guid Owner, string Folder, uint Since)> HeaderCalls { get; } = [];
    public List<(Guid Owner, string Query)> Searches { get; } = [];
    /// <summary>How often a mailbox was opened.</summary>
    public int Opens;

    public FakeMailServer Connect(Guid owner, Guid account) { var s = new FakeMailServer(); Servers[account] = (owner, s); return s; }

    public Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        Interlocked.Increment(ref Opens);
        return Task.FromResult<IMailServer?>(Servers.TryGetValue(accountId, out var s) && s.Owner == ownerId ? new Recording(this, ownerId, s.Server) : null);
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AccountRef>>([.. Servers.Select(s => new AccountRef(s.Value.Owner, s.Key))]);

    sealed class Recording(PerPersonMailboxes f, Guid owner, FakeMailServer s) : IMailServer
    {
        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => s.FoldersAsync(ct);
        public Task<MailFolder?> InboxAsync(CancellationToken ct) => s.InboxAsync(ct);
        public Task<bool> WaitForChangeAsync(string folder, TimeSpan max, CancellationToken ct) => s.WaitForChangeAsync(folder, max, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string folder, uint since, int max, CancellationToken ct) { lock (f.HeaderCalls) f.HeaderCalls.Add((owner, folder, since)); return s.HeadersAsync(folder, since, max, ct); }
        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folder, IReadOnlyList<uint> uids, CancellationToken ct) => s.ArrivalsAsync(folder, uids, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folder, uint before, int max, CancellationToken ct) => s.HeadersBeforeAsync(folder, before, max, ct);
        public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folder, IReadOnlyList<string> ids, CancellationToken ct) => s.FindAsync(folder, ids, ct);
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => s.RolesAsync(ct);
        public Task<FolderMarks> MarksAsync(string folder, CancellationToken ct) => s.MarksAsync(folder, ct);
        public Task<FolderHits> UnsubscribableAsync(string f, uint from, uint to, CancellationToken ct) => s.UnsubscribableAsync(f, from, to, ct);
        public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => s.CreateFolderAsync(name, ct);
        public Task<ListHeaders> ListHeadersAsync(string f, uint uid, CancellationToken ct) => s.ListHeadersAsync(f, uid, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folder, IReadOnlyList<uint> uids, CancellationToken ct) => s.HeadersOfAsync(folder, uids, ct);
        public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folder, IReadOnlyList<uint> uids, CancellationToken ct) => s.LabelsAsync(folder, uids, ct);
        public Task AddLabelsAsync(string folder, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => s.AddLabelsAsync(folder, uids, labels, ct);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null) { lock (f.Searches) f.Searches.Add((owner, query)); return s.SearchAsync(query, max, ct, days); }
        public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => SearchHits.Of(SearchAsync(query, max, ct, filter.Days));
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) => s.ReadThreadAsync(mails, ct);
        public Task<MailFile?> FileAsync(ThreadRef mail, string part, CancellationToken ct) => s.FileAsync(mail, part, ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) => s.ThreadMembersAsync(threadId, ct);
        public Task<MailBody> BodyAsync(string folder, uint uid, bool markSeen, CancellationToken ct) => s.BodyAsync(folder, uid, markSeen, ct);
        public Task<Stream> AttachmentAsync(string folder, uint uid, string part, CancellationToken ct) => s.AttachmentAsync(folder, uid, part, ct);
        public Task MoveAsync(string folder, IReadOnlyList<uint> uids, string target, CancellationToken ct) => s.MoveAsync(folder, uids, target, ct);
        public Task SetFlagsAsync(string folder, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => s.SetFlagsAsync(folder, uids, seen, starred, ct);
        public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) => s.SaveDraftAsync(mail, ct);
        public Task DeleteAsync(string folder, IReadOnlyList<uint> uids, CancellationToken ct) => s.DeleteAsync(folder, uids, ct);
        public Task SendAsync(OutgoingMail mail, CancellationToken ct) => s.SendAsync(mail, ct);
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => s.WasSentAsync(messageId, ct);
        public bool IsGmail => s.IsGmail;
        public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => s.KeepSentAsync(mail, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
