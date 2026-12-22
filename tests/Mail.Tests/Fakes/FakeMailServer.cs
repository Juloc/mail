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

    public MailHeader Add(string folder, string from, string subject, string text, bool seen = false, bool starred = false, DateTimeOffset? date = null)
    {
        var uid = (uint)(Mails.Count(m => m.FolderId == folder) + 1);
        var h = new MailHeader(folder, uid, $"g{Mails.Count + 1}", $"t{Mails.Count + 1}", from, subject, date ?? DateTimeOffset.UnixEpoch.AddDays(20000 + Mails.Count),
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
        var bodies = all.Select(m => Bodies[(folder, m.Uid)]).ToList();
        for (var i = 0; i < all.Count; i++)
        {
            var now = all[i] with { Uid = uids[i] };
            Mails[Mails.IndexOf(all[i])] = now;
            Bodies[(folder, now.Uid)] = bodies[i] with { Header = now };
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

    /// <summary>The files and pictures of a mail by its id, and their bytes by id and part; <see cref="FileReads"/> holds every file that was asked for, <see cref="Read"/> every mail a conversation read handed out.</summary>
    public Dictionary<string, List<ThreadFile>> Files { get; } = [];
    public Dictionary<string, List<InlinePicture>> Pictures { get; } = [];
    public Dictionary<(string Id, string Part), byte[]> FileData { get; } = [];
    public List<(string Id, string Part)> FileReads { get; } = [];
    public List<string> Read { get; } = [];
    /// <summary>A mailbox that does not answer (a read waits until it is given up), one that is away, and one whose flags cannot be changed.</summary>
    public bool Hang { get; set; }
    public bool Away { get; set; }
    public bool FailFlags { get; set; }
    /// <summary>Mails that are read but cannot be prepared for the page: their pictures fail when they are looked at.</summary>
    public HashSet<string> Broken { get; } = [];
    /// <summary>A read of mails waits until this is set free; <see cref="Waiting"/> says that one is waiting.</summary>
    public TaskCompletionSource? Held { get; set; }
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>When the server took a mail in, when that is not what its Date line says.</summary>
    public Dictionary<string, DateTimeOffset> Arrived { get; } = [];
    /// <summary>Mails that carry Gmail's label "\Sent" when read (sent mail that was archived, or the person's own mail to themself).</summary>
    public HashSet<string> LabelledSent { get; } = [];

    private sealed class BrokenList : IReadOnlyList<InlinePicture>
    {
        private static InvalidOperationException Fault => new("a made-up fault while the page is put together");
        public int Count => throw Fault;
        public InlinePicture this[int index] => throw Fault;
        public IEnumerator<InlinePicture> GetEnumerator() => throw Fault;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private async Task Answer(CancellationToken ct)
    {
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (Away) throw new MailServerException("mail.unreachable", "The mail server could not be reached.");
    }

    // in the folder named, else anywhere (the server's "all mail"); the remembered UID is never taken alone
    private MailHeader? Locate(ThreadRef r) =>
        r.GmailId.Length == 0 ? null : Mails.FirstOrDefault(m => m.FolderId == r.FolderId && m.GmailId == r.GmailId) ?? Mails.FirstOrDefault(m => m.GmailId == r.GmailId);

    public async Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct)
    {
        await Answer(ct);
        var left = Folders.Where(f => f.Role is "drafts" or "trash" or "junk").Select(f => f.Id).ToHashSet();
        return [.. Mails.Where(m => m.ThreadId == threadId && m.GmailId.Length > 0 && !left.Contains(m.FolderId)).DistinctBy(m => m.GmailId).Select(m => new ThreadMember(m.GmailId, Arrived.GetValueOrDefault(m.GmailId, m.Date)))];
    }

    public async Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct)
    {
        await Answer(ct);
        if (Held is { } held)
        {
            Waiting.TrySetResult();
            await held.Task.WaitAsync(ct);
        }
        var result = new List<ThreadMail>();
        foreach (var r in mails)
        {
            if (Locate(r) is not { } h) continue;
            Read.Add(h.GmailId);
            var body = Bodies[(h.FolderId, h.Uid)];
            result.Add(new ThreadMail(h, body.To, body.Cc, body.Text, body.Html, Files.GetValueOrDefault(h.GmailId) ?? [],
                Broken.Contains(h.GmailId) ? new BrokenList() : Pictures.GetValueOrDefault(h.GmailId) ?? [], Sent: LabelledSent.Contains(h.GmailId), ReplyTo: body.ReplyTo, Arrived: Arrived.GetValueOrDefault(h.GmailId, h.Date)));
        }
        return result;
    }

    public async Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct)
    {
        await Answer(ct);
        if (Locate(mail) is not { } h || Files.GetValueOrDefault(h.GmailId)?.FirstOrDefault(f => f.PartId == partId) is not { } file) return null;
        FileReads.Add((h.GmailId, partId));
        return new MailFile(file.Name, file.ContentType, FileData.GetValueOrDefault((h.GmailId, partId)) ?? [1, 2, 3]);
    }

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
        foreach (var uid in uids)
        {
            Moves.Add((folderId, uid, targetFolderId));
            var moved = Mails.FirstOrDefault(m => m.FolderId == folderId && m.Uid == uid);
            Mails.RemoveAll(m => m.FolderId == folderId && m.Uid == uid);
            if (PlaceMoves && moved is not null) Mails.Add(moved with { FolderId = targetFolderId, Uid = Mails.Where(m => m.FolderId == targetFolderId).Select(m => m.Uid).DefaultIfEmpty(0u).Max() + 1 });
        }
        return Task.CompletedTask;
    }

    public Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct)
    {
        if (FailFlags) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        foreach (var uid in uids) Replace(folderId, uid, h => h with { Seen = seen ?? h.Seen, Starred = starred ?? h.Starred });
        return Task.CompletedTask;
    }

    public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) { Drafts.Add(mail); return Task.FromResult((uint)Drafts.Count); }

    /// <summary>Every mail handed to <see cref="SendAsync"/>, also one that then failed.</summary>
    public List<OutgoingMail> Tries { get; } = [];
    /// <summary>What happens before the server takes a mail: a throw means it never got it.</summary>
    public Func<OutgoingMail, CancellationToken, Task>? BeforeTaking { get; set; }
    /// <summary>What happens after the server took the mail (it is in <see cref="Sent"/>): a throw is a connection that broke, or an app that stopped, before the answer was seen.</summary>
    public Func<OutgoingMail, CancellationToken, Task>? AfterTaking { get; set; }
    /// <summary>When set, asking Sent fails with it.</summary>
    public Exception? LookFault { get; set; }
    public int Looks { get; private set; }

    public async Task SendAsync(OutgoingMail mail, CancellationToken ct)
    {
        lock (Tries) Tries.Add(mail);
        if (BeforeTaking is { } before) await before(mail, ct);
        lock (Sent) Sent.Add(mail);
        if (AfterTaking is { } after) await after(mail, ct);
    }

    public Task<bool> WasSentAsync(string messageId, CancellationToken ct)
    {
        Looks++;
        if (LookFault is { } fault) throw fault;
        lock (Sent) return Task.FromResult(Sent.Any(m => m.MessageId == messageId));
    }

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

    /// <summary>Accounts whose mailbox does not open: the fault it fails with.</summary>
    public Dictionary<Guid, Exception> Closed { get; } = [];
    /// <summary>Accounts whose mailbox never answers and does not watch the token.</summary>
    public Dictionary<Guid, TaskCompletionSource> Hanging { get; } = [];

    public async Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        if (Closed.TryGetValue(accountId, out var fault)) throw fault;
        if (Hanging.TryGetValue(accountId, out var until)) await until.Task;
        return Accounts.TryGetValue(accountId, out var a) && a.Owner == ownerId ? new Shared(a.Server) : null;
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AccountRef>>([.. Accounts.Select(a => new AccountRef(a.Value.Owner, a.Key))]);

    /// <summary>Keeps the shared fake alive when a caller disposes its handle.</summary>
    sealed class Shared(FakeMailServer s) : IMailServer
    {
        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => s.FoldersAsync(ct);
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string f, uint since, int max, CancellationToken ct) => s.HeadersAsync(f, since, max, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string f, uint before, int max, CancellationToken ct) => s.HeadersBeforeAsync(f, before, max, ct);
        public Task<IReadOnlyDictionary<string, uint>> FindAsync(string f, IReadOnlyList<string> ids, CancellationToken ct) => s.FindAsync(f, ids, ct);
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> m, CancellationToken ct) => s.ReadThreadAsync(m, ct);
        public Task<MailFile?> FileAsync(ThreadRef m, string part, CancellationToken ct) => s.FileAsync(m, part, ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string t, CancellationToken ct) => s.ThreadMembersAsync(t, ct);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string q, int max, CancellationToken ct) => s.SearchAsync(q, max, ct);
        public Task<MailBody> BodyAsync(string f, uint uid, bool markSeen, CancellationToken ct) => s.BodyAsync(f, uid, markSeen, ct);
        public Task<Stream> AttachmentAsync(string f, uint uid, string part, CancellationToken ct) => s.AttachmentAsync(f, uid, part, ct);
        public Task MoveAsync(string f, IReadOnlyList<uint> uids, string target, CancellationToken ct) => s.MoveAsync(f, uids, target, ct);
        public Task SetFlagsAsync(string f, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => s.SetFlagsAsync(f, uids, seen, starred, ct);
        public Task<uint> SaveDraftAsync(OutgoingMail m, CancellationToken ct) => s.SaveDraftAsync(m, ct);
        public Task SendAsync(OutgoingMail m, CancellationToken ct) => s.SendAsync(m, ct);
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => s.WasSentAsync(messageId, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
