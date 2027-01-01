using Mail.Data.Mailbox;

namespace Mail.Tests.Fakes;

/// <summary>
/// An in-memory mailbox with made-up mail, for every test that does not test the real server. It records what was sent, moved and flagged.
/// It behaves like Gmail: <see cref="Mails"/> holds where each mail is labelled (one entry per folder it shows in; a mail without any label sits in All Mail), All Mail shows every mail outside the trash and spam, a move out of All Mail keeps the mail there,
/// the trash and spam take every label off, and a flag is the mail's own in every folder.
/// </summary>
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
    /// <summary>A move puts the mail into the target folder under a new UID (as the real server does), so a test can find it there and move it back. Off: what is moved is simply gone.</summary>
    public bool PlaceMoves { get; set; } = true;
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
    /// <summary>A Gmail server files what it sends itself; anywhere else Mail puts the copy into Sent (<see cref="Kept"/>).</summary>
    public bool IsGmail { get; set; } = true;
    public List<OutgoingMail> Kept { get; } = [];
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
        while (Mails.Any(m => m.FolderId == folder && m.Uid == uid)) uid++;
        var n = ++_added;                                                   // a mail id is never given twice, also after mails left
        var h = new MailHeader(folder, uid, NoIds ? "" : $"g{n}", $"t{n}", from, subject, date ?? DateTimeOffset.UnixEpoch.AddDays(20000 + Mails.Count),
            text.Length > 200 ? text[..200] : text, seen, starred, false, text.Length);
        Mails.Add(h);
        _top[folder] = Math.Max(_top.GetValueOrDefault(folder), uid);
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

    private readonly Dictionary<string, uint> _allUids = [];
    private uint _nextAll = 100_000;

    private string Role(string folder) => Folders.FirstOrDefault(f => f.Id == folder)?.Role ?? "label";
    private bool Aside(string folder) => Role(folder) is "trash" or "junk";

    private static bool Same(MailHeader a, MailHeader b) => a.GmailId.Length > 0 ? a.GmailId == b.GmailId : a.FolderId == b.FolderId && a.Uid == b.Uid;

    /// <summary>The mails a folder shows: its own entries; All Mail shows every mail outside the trash and spam, each once.</summary>
    public List<MailHeader> In(string folder)
    {
        if (Role(folder) != "all") return [.. Mails.Where(m => m.FolderId == folder)];
        var shown = Mails.Where(m => m.FolderId == folder).ToList();
        var ids = shown.Where(m => m.GmailId.Length > 0).Select(m => m.GmailId).ToHashSet(StringComparer.Ordinal);      // a mail without an id is never the same as one of another folder
        foreach (var m in Mails.Where(m => m.FolderId != folder && !Aside(m.FolderId)))
        {
            if (m.GmailId.Length > 0 && !ids.Add(m.GmailId)) continue;
            var key = m.GmailId.Length > 0 ? m.GmailId : m.FolderId + ":" + m.Uid;
            if (!_allUids.TryGetValue(key, out var uid)) _allUids[key] = uid = ++_nextAll;
            shown.Add(m with { FolderId = folder, Uid = uid });
        }
        return shown;
    }

    // the highest number a folder has given: a mail that comes (back) into a folder never gets a number that was used, as on a real server
    private readonly Dictionary<string, uint> _top = [];

    private void Place(MailHeader mail, string folder)
    {
        var top = Math.Max(_top.GetValueOrDefault(folder), Mails.Where(m => m.FolderId == folder).Select(m => m.Uid).DefaultIfEmpty(0u).Max());
        _top[folder] = top + 1;
        var placed = mail with { FolderId = folder, Uid = top + 1 };
        var body = Bodies.Values.FirstOrDefault(b => mail.GmailId.Length > 0 && b.Header.GmailId == mail.GmailId);
        Mails.Add(placed);
        if (body is not null) Bodies[(folder, placed.Uid)] = body with { Header = placed };
    }

    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MailFolder>>(Folders);

    public Task<MailFolder?> InboxAsync(CancellationToken ct) => Task.FromResult(Folders.FirstOrDefault(f => f.Role == "inbox"));

    public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(Folders.DistinctBy(f => f.Id).ToDictionary(f => f.Id, f => f.Role));

    private Task<IReadOnlyList<MailHeader>> Run(string folderId, Func<IReadOnlyList<MailHeader>> work) { FailIfTold(folderId); return Task.FromResult(work()); }

    private void FailIfTold(string folderId)
    {
        HeaderRequests[folderId] = HeaderRequests.GetValueOrDefault(folderId) + 1;
        if (Dead) throw new MailServerException("mail.unreachable", "The mail server could not be reached.", new MailKit.ServiceNotConnectedException("not connected"));
        if (ConnectionKillers.Contains(folderId)) { Dead = true; throw new MailServerException("mail.imap_protocol", "The mail server sent an answer that could not be understood.", new MailKit.Net.Imap.ImapProtocolException("garbled")); }
        if (RefusedFolders.Contains(folderId)) throw new MailServerException("mail.imap_command", "The mail server refused a command.", new InvalidOperationException("NO secret words of the server"));
        if (FailingFolders.Contains(folderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.", new InvalidOperationException("secret words of the server")); }

    /// <summary>Called when the heads above a UID have been taken and before they are handed out (the folder and how many were asked for): a test holds a sync round here, with what it has read already old.</summary>
    public Func<string, int, Task>? AfterHeads { get; set; }

    /// <summary>A head as a server hands it out: with the time it took the mail in (<see cref="Arrived"/>, else the Date line).</summary>
    private MailHeader Stamped(MailHeader h) => h with { Arrived = Arrived.GetValueOrDefault(h.GmailId, h.Date) };

    /// <summary>Every list of UIDs <see cref="ArrivalsAsync"/> was asked for.</summary>
    public List<(string Folder, int Count)> ArrivalsAsked { get; } = [];

    public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        ArrivalsAsked.Add((folderId, uids.Count));
        return Task.FromResult<IReadOnlyDictionary<uint, DateTimeOffset>>(In(folderId).Where(m => uids.Contains(m.Uid)).ToDictionary(m => m.Uid, m => Stamped(m).Arrived!.Value));
    }

    public async Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct)
    {
        var heads = await Run(folderId, () => In(folderId).Where(m => m.Uid > sinceUid).OrderBy(m => m.Uid).Take(max).Select(Stamped).ToList());
        if (AfterHeads is { } hold) await hold(folderId, max);
        return heads;
    }

    public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct) =>
        Run(folderId, () => In(folderId).Where(m => m.Uid < beforeUid).OrderByDescending(m => m.Uid).Take(max).OrderBy(m => m.Uid).Select(Stamped).ToList());

    public Task<FolderMarks> MarksAsync(string folderId, CancellationToken ct)
    {
        if (FailingFolders.Contains(folderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        var mails = In(folderId).ToList();
        return Task.FromResult(new FolderMarks(0, [.. mails.Where(m => !m.Seen).Select(m => m.Uid)], [.. mails.Where(m => m.Starred).Select(m => m.Uid)]));
    }

    /// <summary>The ids of mails with the header List-Unsubscribe.</summary>
    public HashSet<string> Unsubscribable { get; } = [];
    public List<(string Folder, uint From, uint To)> UnsubscribeAsked { get; } = [];

    public Task<FolderHits> UnsubscribableAsync(string folderId, uint fromUid, uint toUid, CancellationToken ct)
    {
        if (FailingFolders.Contains(folderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        UnsubscribeAsked.Add((folderId, fromUid, toUid));
        return Task.FromResult(new FolderHits(0, [.. In(folderId).Where(m => m.Uid >= fromUid && m.Uid <= toUid && Unsubscribable.Contains(m.GmailId)).Select(m => m.Uid)]));
    }

    /// <summary>A server that does not let a folder be made.</summary>
    public bool RefuseCreate { get; set; }

    public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct)
    {
        if (RefuseCreate) throw new MailServerException("mail.imap_command", "The mail server refused a command.");
        var made = new MailFolder(name, name, "label", 0);
        Folders.Add(made);
        return Task.FromResult(made);
    }

    /// <summary>The list headers of mails, by their id.</summary>
    public Dictionary<string, ListHeaders> ListHeadersOf { get; } = [];

    public Task<ListHeaders> ListHeadersAsync(string folderId, uint uid, CancellationToken ct) =>
        Task.FromResult(In(folderId).FirstOrDefault(m => m.Uid == uid) is { } m && ListHeadersOf.TryGetValue(m.GmailId, out var h) ? h : new ListHeaders(null, null));

    /// <summary>The blind copies of a mail (a draft keeps them), by its id.</summary>
    public Dictionary<string, List<string>> Bccs { get; } = [];

    /// <summary>Runs when heads are asked for, so a test can stop a request right there.</summary>
    public Action? OnHeadersOf { get; set; }

    public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        OnHeadersOf?.Invoke();
        return Task.FromResult<IReadOnlyList<MailHeader>>([.. In(folderId).Where(m => uids.Contains(m.Uid)).OrderBy(m => m.Uid).Select(Stamped)]);
    }

    /// <summary>Folders whose search for mail ids fails, so a test can have one of two lookups of a step fail.</summary>
    public HashSet<string> FailingFinds { get; } = [];

    public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct)
    {
        if (FailingFinds.Contains(folderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<uint>>>(In(folderId).Where(m => m.GmailId.Length > 0 && gmailIds.Contains(m.GmailId)).GroupBy(m => m.GmailId).ToDictionary(g => g.Key, g => (IReadOnlyList<uint>)[.. g.Select(m => m.Uid).Order()]));
    }

    public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<uint, IReadOnlyList<string>>>(In(folderId).Where(m => uids.Contains(m.Uid)).ToDictionary(m => m.Uid, m => (IReadOnlyList<string>)LabelsOf(m.GmailId)));

    /// <summary>The Gmail labels of a mail: the inbox and every label folder it shows in.</summary>
    public string[] LabelsOf(string gmailId) =>
        [.. Mails.Where(m => m.GmailId == gmailId).Select(m => Role(m.FolderId) switch { "inbox" => "\\Inbox", "label" => m.FolderId, _ => null }).OfType<string>().Distinct().Order(StringComparer.Ordinal)];

    public Task AddLabelsAsync(string folderId, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct)
    {
        FailWrite(folderId);
        foreach (var mail in In(folderId).Where(m => uids.Contains(m.Uid)).ToList())
            foreach (var label in labels) Label(mail, label == "\\Inbox" ? "INBOX" : label);
        return Task.CompletedTask;
    }

    /// <summary>Puts a label on a mail (the mail then shows in that folder too); a system label other than the inbox does nothing.</summary>
    public void Label(MailHeader mail, string folder)
    {
        if (folder.StartsWith('\\') || Mails.Any(m => Same(m, mail) && m.FolderId == folder)) return;
        Mails.RemoveAll(m => Same(m, mail) && Role(m.FolderId) == "all");
        Place(mail, folder);
    }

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
    /// <summary>A read of mails waits until this is set free; <see cref="ReadWaiting"/> says that one is waiting.</summary>
    public TaskCompletionSource? Held { get; set; }
    public TaskCompletionSource ReadWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    /// <summary>A slow mailbox: every question about a conversation is answered this much later.</summary>
    public TimeSpan Delay { get; set; }

    private async Task Answer(CancellationToken ct)
    {
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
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

    /// <summary>The topmost Authentication-Results header of a mail, by its id; none: the server found nothing.</summary>
    public Dictionary<string, string> Authentication { get; } = [];

    public async Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct)
    {
        await Answer(ct);
        if (Held is { } held)
        {
            ReadWaiting.TrySetResult();
            await held.Task.WaitAsync(ct);
        }
        var result = new List<ThreadMail>();
        foreach (var r in mails)
        {
            if (Locate(r) is not { } h) continue;
            Read.Add(h.GmailId);
            var body = Bodies[(h.FolderId, h.Uid)];
            result.Add(new ThreadMail(h, body.To, body.Cc, body.Text, body.Html, Files.GetValueOrDefault(h.GmailId) ?? [],
                Broken.Contains(h.GmailId) ? new BrokenList() : Pictures.GetValueOrDefault(h.GmailId) ?? [], Sent: LabelledSent.Contains(h.GmailId), ReplyTo: body.ReplyTo, Arrived: Arrived.GetValueOrDefault(h.GmailId, h.Date), MessageId: body.MessageId, References: body.References, InReplyTo: body.InReplyTo, Bcc: Bccs.GetValueOrDefault(h.GmailId), Authentication: Authentication.GetValueOrDefault(h.GmailId)));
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

    /// <summary>The days every search was limited to, in order (null: none).</summary>
    public List<SearchDays?> SearchedDays { get; } = [];
    /// <summary>Every search fails as a mail server fault; reading goes on.</summary>
    public bool FailSearches { get; set; }

    public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => SearchHits.Of(SearchAsync(query, max, ct, filter.Days));

    public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null)
    {
        Searches.Add(query);
        SearchedDays.Add(days);
        if (FailSearches) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        if (query.StartsWith("category:promotions", StringComparison.Ordinal)) return Task.FromResult<IReadOnlyList<MailHeader>>(Promotions.Take(max).ToList());
        // Gmail searches All Mail: a hit names that folder and its number there
        var all = Folders.FirstOrDefault(f => f.Role == "all") is { } a ? In(a.Id) : Mails;
        return Task.FromResult<IReadOnlyList<MailHeader>>(all.Where(m => m.Subject.Contains(query, StringComparison.OrdinalIgnoreCase) || m.Snippet.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderByDescending(m => m.Uid).Take(max).Select(Stamped).ToList());
    }

    public Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct)
    {
        var mail = In(folderId).FirstOrDefault(m => m.Uid == uid) ?? throw new MailServerException("mail.message_missing", "The mail does not exist on the mail server (any more).");
        var body = Bodies.GetValueOrDefault((folderId, uid)) ?? Bodies.Values.First(b => b.Header.GmailId == mail.GmailId);
        if (markSeen) Replace(folderId, uid, h => h with { Seen = true });
        return Task.FromResult(body with { Header = markSeen ? mail with { Seen = true } : mail });
    }

    public Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));

    /// <summary>Runs before a move is done, so a test can stop or cut off a run right there.</summary>
    public Func<Task>? BeforeMove { get; set; }

    /// <summary>Mails a move leaves where they are: it moves the others and then fails, as a server that does a command only in part.</summary>
    public HashSet<string> RefusedMails { get; } = [];

    public async Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct)
    {
        if (BeforeMove is { } hook) await hook();
        FailWrite(folderId);
        if (FailingTargets.Contains(targetFolderId)) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        var shown = In(folderId);
        var refused = false;
        foreach (var uid in uids)
        {
            var mail = shown.FirstOrDefault(m => m.Uid == uid);
            if (mail is not null && RefusedMails.Contains(mail.GmailId)) { refused = true; continue; }
            Moves.Add((folderId, uid, targetFolderId));
            if (mail is { } moved) Move(moved, folderId, targetFolderId);
        }
        if (refused) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        LoseAnswer();
    }

    private void Move(MailHeader moved, string from, string to)
    {
        var fromAll = Role(from) == "all";
        if (!PlaceMoves) { if (!fromAll || Aside(to)) Mails.RemoveAll(m => m.FolderId == from && m.Uid == moved.Uid); return; }
        if (Aside(to))
        {
            Mails.RemoveAll(m => Same(m, moved));          // the trash and spam take every label off
            Place(moved, to);
            return;
        }
        if (Role(to) == "all")
        {
            if (fromAll) return;
            Mails.RemoveAll(m => m.FolderId == from && m.Uid == moved.Uid);
            if (!Mails.Any(m => Same(m, moved) && !Aside(m.FolderId))) Place(moved, to);
            return;
        }
        if (!fromAll) Mails.RemoveAll(m => m.FolderId == from && m.Uid == moved.Uid);          // a move out of All Mail keeps the mail there
        Mails.RemoveAll(m => Same(m, moved) && Role(m.FolderId) == "all");
        if (!Mails.Any(m => Same(m, moved) && m.FolderId == to)) Place(moved, to);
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
        if (FailFlags) throw new MailServerException("mail.failed", "The mail server answered with an error.");
        FailWrite(folderId);
        foreach (var uid in uids) FlagChanges.Add((folderId, uid, seen, starred));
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

    public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct)
    {
        if (!IsGmail) lock (Sent) Kept.Add(mail);
        return Task.CompletedTask;
    }

    public Task<bool> WasSentAsync(string messageId, CancellationToken ct)
    {
        Looks++;
        if (LookFault is { } fault) throw fault;
        // only Gmail files what it took: elsewhere the Sent folder holds what Mail put there
        lock (Sent) return Task.FromResult((IsGmail ? Sent : Kept).Any(m => m.MessageId == messageId));
    }

    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

    void Replace(string folder, uint uid, Func<MailHeader, MailHeader> change)
    {
        if (In(folder).FirstOrDefault(m => m.Uid == uid) is not { } mail) return;
        for (var i = 0; i < Mails.Count; i++)
            if (Same(Mails[i], mail)) Mails[i] = change(Mails[i]);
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
        public Task<MailFolder?> InboxAsync(CancellationToken ct) => s.InboxAsync(ct);
        public Task<bool> WaitForChangeAsync(string f, TimeSpan max, CancellationToken ct) => s.WaitForChangeAsync(f, max, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string f, uint since, int max, CancellationToken ct) => s.HeadersAsync(f, since, max, ct);
        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => s.ArrivalsAsync(f, uids, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string f, uint before, int max, CancellationToken ct) => s.HeadersBeforeAsync(f, before, max, ct);
        public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string f, IReadOnlyList<string> ids, CancellationToken ct) => s.FindAsync(f, ids, ct);
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> m, CancellationToken ct) => s.ReadThreadAsync(m, ct);
        public Task<MailFile?> FileAsync(ThreadRef m, string part, CancellationToken ct) => s.FileAsync(m, part, ct);
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string t, CancellationToken ct) => s.ThreadMembersAsync(t, ct);
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string q, int max, CancellationToken ct, SearchDays? days = null) => s.SearchAsync(q, max, ct, days);
        public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => SearchHits.Of(SearchAsync(query, max, ct, filter.Days));
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => s.RolesAsync(ct);
        public Task<FolderMarks> MarksAsync(string f, CancellationToken ct) => s.MarksAsync(f, ct);
        public Task<FolderHits> UnsubscribableAsync(string f, uint from, uint to, CancellationToken ct) => s.UnsubscribableAsync(f, from, to, ct);
        public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => s.CreateFolderAsync(name, ct);
        public Task<ListHeaders> ListHeadersAsync(string f, uint uid, CancellationToken ct) => s.ListHeadersAsync(f, uid, ct);
        public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => s.HeadersOfAsync(f, uids, ct);
        public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => s.LabelsAsync(f, uids, ct);
        public Task AddLabelsAsync(string f, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => s.AddLabelsAsync(f, uids, labels, ct);
        public Task<MailBody> BodyAsync(string f, uint uid, bool markSeen, CancellationToken ct) => s.BodyAsync(f, uid, markSeen, ct);
        public Task<Stream> AttachmentAsync(string f, uint uid, string part, CancellationToken ct) => s.AttachmentAsync(f, uid, part, ct);
        public Task MoveAsync(string f, IReadOnlyList<uint> uids, string target, CancellationToken ct) => s.MoveAsync(f, uids, target, ct);
        public Task SetFlagsAsync(string f, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => s.SetFlagsAsync(f, uids, seen, starred, ct);
        public Task<uint> SaveDraftAsync(OutgoingMail m, CancellationToken ct) => s.SaveDraftAsync(m, ct);
        public Task DeleteAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) => s.DeleteAsync(f, uids, ct);
        public Task SendAsync(OutgoingMail m, CancellationToken ct) => s.SendAsync(m, ct);
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => s.WasSentAsync(messageId, ct);
        public bool IsGmail => s.IsGmail;
        public Task KeepSentAsync(OutgoingMail m, CancellationToken ct) => s.KeepSentAsync(m, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal static class SearchHits
{
    public static async Task<IReadOnlyList<SearchHit>> Of(Task<IReadOnlyList<MailHeader>> search) => [.. (await search).Select(h => new SearchHit(h.FolderId, h.Uid, h.GmailId))];
}
