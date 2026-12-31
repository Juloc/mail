using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using Base.Web.Net;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;

namespace Mail.Data.Mailbox;

/// <summary>
/// What a test may change about the connection. Certificates are always checked; only test code passes a callback here (GreenMail's certificate is self-signed). The factory never reads this from
/// configuration, so a setting cannot switch the check off. <c>Outbound</c> is the rule of the address check (SEC-09); without it the strictest applies (a public name only), so a test that talks to GreenMail on
/// 127.0.0.1 names the rules it needs. <c>Protocol</c> records the IMAP commands, so a test can see what was asked of the server.
/// </summary>
public sealed record MailServerOptions(RemoteCertificateValidationCallback? ServerCertificateValidation = null, OutboundRules? Outbound = null, IProtocolLogger? Protocol = null);

/// <summary>
/// <see cref="IMailServer"/> on MailKit: IMAP and SMTP at the account's own servers, encrypted from the first byte or by STARTTLS as the account says, never as plain text (<see cref="MailSecurity"/>).
/// One instance is one open IMAP connection for one request, one sync round or one inbox watcher (the contract). The app password is held only for the SMTP login of <see cref="SendAsync"/> and never written to a log or an exception.
/// </summary>
public sealed partial class MailKitServer : IMailServer, IPooledServer
{
    private const int MaxSnippet = 200;
    private const int MaxFolders = 500;
    private const int Timeout = 30_000;

    private readonly ImapClient _imap;
    private readonly MailAccount _account;
    private string? _password;          // needed for the SMTP sign-in only; a connection that is kept ready forgets it
    private readonly MailServerOptions? _options;
    private readonly bool _gmail, _objectId;
    private List<IMailFolder>? _folders;
    private Dictionary<string, string>? _roles;

    private MailKitServer(ImapClient imap, MailAccount account, string password, MailServerOptions? options)
    {
        _imap = imap;
        _account = account;
        _password = password;
        _options = options;
        _gmail = imap.Capabilities.Contains(ImapCapability.GMailExt1);
        _objectId = imap.Capabilities.Contains(ImapCapability.ObjectID);
    }

    /// <summary>Whether the server is Gmail (its extensions): it files sent mail itself, keeps every mail under all mail and labels, not folders, hold them.</summary>
    public bool IsGmail => _gmail;

    /// <summary>Whether the topmost Authentication-Results of a mail counts: only Gmail's own word is known here. At another server a sender could have written the header themselves.</summary>
    private bool Trusted => _account.Kind != AccountKind.Other;

    /// <summary>Connects and signs in over IMAP. Throws <see cref="MailServerException"/> with a stable code and a message without the password.</summary>
    public static async Task<MailKitServer> ConnectAsync(MailAccount account, string password, MailServerOptions? options, CancellationToken ct)
    {
        var questions = new QuestionCounter(options?.Protocol);
        var imap = new ImapClient(questions);
        imap.Timeout = Timeout;
        if (options?.ServerCertificateValidation is { } check) imap.ServerCertificateValidationCallback = check;
        try
        {
            // the connection is made by the base's outside-address check (SEC-09): no internal address is ever reached; MailKit then speaks TLS over that stream and checks the certificate
            var stream = await Outbound.ConnectAsync(account.ImapHost, account.ImapPort, options?.Outbound ?? new OutboundRules(), ct);
            await imap.ConnectAsync(stream, account.ImapHost, account.ImapPort, Encrypted(account.ImapSecurity), ct);
            await imap.AuthenticateAsync(account.Login, password, ct);
        }
        catch (Exception e)
        {
            var plain = !imap.IsSecure;
            imap.Dispose();
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw Connecting(e, plain);
        }
        return new MailKitServer(imap, account, password, options) { _counter = questions };
    }

    /// <summary>The way MailKit is told to encrypt: STARTTLS is required, a server that does not offer it is not talked to.</summary>
    private static SecureSocketOptions Encrypted(string security) => security == MailSecurity.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect;

    /// <summary>A failure while connecting or signing in; <paramref name="plain"/>: the connection was not encrypted yet.</summary>
    private static MailServerException Connecting(Exception e, bool plain) => e switch
    {
        // not the caller's stop: the time limit of the connection itself
        OperationCanceledException => new("mail.unreachable", "The mail server could not be reached.", new TimeoutException("No answer in time.", e)),
        NotSupportedException when plain => new("mail.tls_failed", "The mail server offers no encryption (STARTTLS).", e),
        _ => Translate(e),
    };

    /// <summary>Turns what MailKit and the network throw into the one exception of the app. The text names no secret; for a refused login the server's own words are left out altogether.</summary>
    internal static MailServerException Translate(Exception e) => e switch
    {
        MailServerException m => m,
        MailKit.Security.AuthenticationException a when a.Message.Contains("imap", StringComparison.OrdinalIgnoreCase) && (a.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase) || a.Message.Contains("not enabled", StringComparison.OrdinalIgnoreCase))
            => new("mail.imap_disabled", "IMAP is switched off for this account."),
        MailKit.Security.AuthenticationException => new("mail.auth_failed", "The mail server did not accept the address or the app password."),
        SslHandshakeException => new("mail.tls_failed", "The encrypted connection to the mail server was not accepted (certificate or encryption).", e),
        System.Security.Authentication.AuthenticationException => new("mail.tls_failed", "The encrypted connection to the mail server was not accepted (certificate or encryption).", e),
        ImapCommandException => new("mail.imap_command", "The mail server refused a command.", e),
        ImapProtocolException => new("mail.imap_protocol", "The mail server sent an answer that could not be understood.", e),
        FolderNotFoundException => new("mail.folder_missing", "The folder does not exist on the mail server.", e),
        SocketException or IOException or TimeoutException or ServiceNotConnectedException => new("mail.unreachable", "The mail server could not be reached.", e),
        _ => new("mail.failed", "The mail server answered with an error.", e),
    };

    /// <summary>Runs one operation and gives every failure the shape of <see cref="MailServerException"/>; a cancellation stays a cancellation.</summary>
    private static async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e); }
    }

    private static async Task Guard(Func<Task> work) => await Guard<object?>(async () => { await work(); return null; });

    // ---- folders ----

    /// <summary>All folders of the personal namespace, asked for with one LIST command.</summary>
    private async Task<List<IMailFolder>> AllFoldersAsync(CancellationToken ct)
    {
        if (_folders is not null) return _folders;
        var result = (await _imap.GetFoldersAsync(_imap.PersonalNamespaces[0], false, ct)).Where(f => f.FullName.Length > 0).Take(MaxFolders).ToList();
        // a server that keeps every folder under the inbox ("INBOX.Sent") does not list the inbox among them
        if (!result.Any(f => f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase))) result.Insert(0, _imap.Inbox);
        _folders = result;
        _roles = RolesOf(result.Select(f => (f.FullName, f.Name, f.Attributes)).ToList(), _gmail, _account.Folders);
        return result;
    }

    private static readonly Dictionary<string, string> NamesOfRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["drafts"] = "drafts", ["draft"] = "drafts", ["sent"] = "sent", ["sent items"] = "sent", ["sent mail"] = "sent", ["sent messages"] = "sent",
        ["trash"] = "trash", ["deleted items"] = "trash", ["deleted messages"] = "trash", ["bin"] = "trash", ["all mail"] = "all", ["starred"] = "starred",
        ["spam"] = "junk", ["junk"] = "junk", ["junk e-mail"] = "junk", ["important"] = "important", ["wichtig"] = "important",
    };

    /// <summary>The usual German and English names on a server that is not Gmail. No "all", "starred" or "important": those are Gmail's, a folder of that name is the person's own.</summary>
    private static readonly Dictionary<string, string> UsualNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["drafts"] = "drafts", ["draft"] = "drafts", ["entw\u00fcrfe"] = "drafts", ["entwurf"] = "drafts",
        ["sent"] = "sent", ["sent items"] = "sent", ["sent mail"] = "sent", ["sent messages"] = "sent", ["gesendet"] = "sent", ["gesendete objekte"] = "sent", ["gesendete elemente"] = "sent", ["gesendete nachrichten"] = "sent",
        ["trash"] = "trash", ["deleted items"] = "trash", ["deleted messages"] = "trash", ["bin"] = "trash", ["papierkorb"] = "trash", ["gel\u00f6schte objekte"] = "trash", ["gel\u00f6schte elemente"] = "trash", ["gel\u00f6scht"] = "trash",
        ["spam"] = "junk", ["junk"] = "junk", ["junk e-mail"] = "junk", ["junk-e-mail"] = "junk", ["spamverdacht"] = "junk", ["unerw\u00fcnscht"] = "junk",
        ["archive"] = "archive", ["archives"] = "archive", ["archived"] = "archive", ["archiv"] = "archive",
    };

    /// <summary>A folder at the top, or right under the inbox ("INBOX.Sent"): only there a name says what the folder is for; "Projects/Trash" is the person's own.</summary>
    private static bool Shallow(string fullName, string name) =>
        fullName.Length == name.Length || (fullName.Length == name.Length + 6 && fullName.StartsWith("INBOX", StringComparison.OrdinalIgnoreCase));

    /// <summary>Gmail's own container of its system folders: never a label of the person, even when the server lists it as selectable.</summary>
    private static bool Container(string fullName) => fullName is "[Gmail]" or "[Google Mail]";

    /// <summary>A folder a person can read: not a pure container (NoSelect) and not a name the server lists but does not have (NonExistent, Gmail does this for some labels); the server refuses to open such a folder.</summary>
    private static bool Selectable(FolderAttributes a) => (a & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0;

    /// <summary>The role of each folder: by the server's special-use attributes first (the inbox, drafts, sent, trash, all mail, starred = Flagged, junk, important, and on a server that is not Gmail the archive); a role no folder has by attribute is then given by the usual name; every other selectable folder is a label. A NoSelect or NonExistent folder has no role.
    /// On Gmail (<paramref name="gmail"/>) the trash is only the folder with the Trash attribute, never a name: a label the person called "Trash" or "Bin" stays a label (deleting for good there would delete mail that is not in the trash).
    /// A folder the person chose by hand (<paramref name="chosen"/>, not on Gmail) has that part, and no other folder does.</summary>
    public static Dictionary<string, string> RolesOf(IReadOnlyList<(string FullName, string Name, FolderAttributes Attributes)> folders, bool gmail = false, FolderChoice? chosen = null)
    {
        var roles = new Dictionary<string, string>();
        var open = folders.Where(f => Selectable(f.Attributes) && !Container(f.FullName)).ToList();
        foreach (var f in open)
        {
            var a = f.Attributes;
            var role = f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) || (a & FolderAttributes.Inbox) != 0 ? "inbox"
                : (a & FolderAttributes.Drafts) != 0 ? "drafts" : (a & FolderAttributes.Sent) != 0 ? "sent" : (a & FolderAttributes.Trash) != 0 ? "trash"
                : (a & FolderAttributes.All) != 0 ? "all" : (a & FolderAttributes.Flagged) != 0 ? "starred"
                : (a & FolderAttributes.Junk) != 0 ? "junk" : (a & FolderAttributes.Important) != 0 ? "important"     // spam and "important" are Gmail's, not the person's labels: the AI never sorts into them
                : !gmail && (a & FolderAttributes.Archive) != 0 ? "archive" : null;
            if (role is not null) roles[f.FullName] = role;
        }
        if (!gmail && chosen is not null)
            foreach (var (folder, role) in new[] { (chosen.Drafts, "drafts"), (chosen.Sent, "sent"), (chosen.Trash, "trash"), (chosen.Archive, "archive") })
            {
                if (folder.Length == 0 || !open.Any(f => f.FullName == folder) || roles.GetValueOrDefault(folder) == "inbox") continue;
                foreach (var other in roles.Where(r => r.Value == role).Select(r => r.Key).ToList()) roles[other] = "label";
                roles[folder] = role;
            }
        var names = gmail ? NamesOfRoles : UsualNames;
        foreach (var f in open.Where(f => !roles.ContainsKey(f.FullName)))
            if (names.TryGetValue(f.Name, out var role) && (gmail || Shallow(f.FullName, f.Name)) && !roles.ContainsValue(role) && !(gmail && role == "trash")) roles[f.FullName] = role;
        foreach (var f in open.Where(f => !roles.ContainsKey(f.FullName))) roles[f.FullName] = "label";
        return roles;
    }

    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => Guard<IReadOnlyList<MailFolder>>(async () =>
    {
        var all = await AllFoldersAsync(ct);
        var list = new List<MailFolder>();
        foreach (var f in all.Where(f => _roles!.ContainsKey(f.FullName)))
        {
            // an open folder's counter is not refreshed by a silent flag store: close it (no expunge) and ask the server
            if (f.IsOpen) await f.CloseAsync(false, ct);
            // a server that refuses the count for one folder (NO/BAD) does not take the other folders with it: that folder shows 0 unread
            try { await f.StatusAsync(StatusItems.Unread | StatusItems.UidValidity, ct); }
            catch (ImapCommandException) { }
            list.Add(new MailFolder(f.FullName, f.Name, _roles![f.FullName], f.Unread, f.Attributes.ToString(), f.UidValidity));
        }
        return list;
    });

    public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => Guard<IReadOnlyDictionary<string, string>>(async () =>
    {
        await AllFoldersAsync(ct);
        return new Dictionary<string, string>(_roles!);
    });

    private async Task<IMailFolder> FolderAsync(string folderId, CancellationToken ct) => await _imap.GetFolderAsync(folderId, ct);

    /// <summary>The folder opened with exactly this access: a read is opened read-only (EXAMINE), so it can never change a flag.</summary>
    private async Task<IMailFolder> OpenAsync(string folderId, FolderAccess access, CancellationToken ct)
    {
        var f = await FolderAsync(folderId, ct);
        if (!f.IsOpen || f.Access != access)
        {
            await f.OpenAsync(access, ct);
            Listen(f);
        }
        return f;
    }

    // ---- changes the server tells of (IDLE) ----

    /// <summary>The server hangs up on a connection that waits too long (Gmail after about 10 minutes), so one wait is never longer.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(9);

    private readonly HashSet<string> _changed = [];
    private string? _awaited;
    private CancellationTokenSource? _wake;

    /// <summary>
    /// Notes every change the server tells about a folder, from the moment it is opened: a server may tell of a new mail in the answer to any command, so a change that arrives while the folder is being read is not lost
    /// before the wait begins. Opening reads the folder's state anew, so what was noted before is forgotten.
    /// </summary>
    private void Listen(IMailFolder f)
    {
        f.CountChanged -= OnChange;
        f.CountChanged += OnChange;
        f.MessageExpunged -= OnChange;
        f.MessageExpunged += OnChange;
        f.MessageFlagsChanged -= OnChange;
        f.MessageFlagsChanged += OnChange;
        _changed.Remove(f.FullName);
    }

    private void OnChange(object? sender, EventArgs e)
    {
        if (sender is not IMailFolder f) return;
        _changed.Add(f.FullName);
        if (f.FullName == _awaited) _wake?.Cancel();
    }

    public Task<MailFolder?> InboxAsync(CancellationToken ct) => Guard<MailFolder?>(async () =>
    {
        var f = _imap.Inbox;
        if (f.IsOpen) await f.CloseAsync(false, ct);          // as in FoldersAsync: an open folder's counter is not refreshed
        try { await f.StatusAsync(StatusItems.Unread | StatusItems.UidValidity, ct); }
        catch (ImapCommandException) { }
        return new MailFolder(f.FullName, f.Name, "inbox", f.Unread, f.Attributes.ToString(), f.UidValidity);
    });

    /// <summary>IMAP IDLE on the folder, opened read-only. A connection that died without a word would keep the wait open for ever, so it counts as lost when the server does not end it in time.</summary>
    public Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) => Guard(async () =>
    {
        if (!_imap.Capabilities.Contains(ImapCapability.Idle)) throw new MailServerException("mail.idle_unsupported", "The mail server cannot tell about changes (no IDLE).");
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        if (_changed.Remove(f.FullName)) return true;
        var wait = max < LongestWait ? max : LongestWait;
        using var done = new CancellationTokenSource(wait);
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lost.CancelAfter(wait + TimeSpan.FromMilliseconds(Timeout));
        (_awaited, _wake) = (f.FullName, done);
        try { await _imap.IdleAsync(done.Token, lost.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new MailServerException("mail.unreachable", "The mail server could not be reached."); }
        finally { (_awaited, _wake) = (null, null); }
        return _changed.Remove(f.FullName);
    });

    // ---- headers ----

    private MessageSummaryItems Items()
    {
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size
            | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText | MessageSummaryItems.InternalDate;
        if (_gmail) items |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId;
        if (_objectId) items |= MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId;
        // the conversation is made from these where the server names none
        if (!_gmail) items |= MessageSummaryItems.References;
        return items;
    }

    private static string Address(MailboxAddress m) => string.IsNullOrWhiteSpace(m.Name) ? m.Address : $"{m.Name} <{m.Address}>";

    private static string Snippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var one = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= MaxSnippet ? one : one[..MaxSnippet];
    }

    private MailHeader ToHeader(string folderId, IMessageSummary s, bool? attachments = null)
    {
        var env = s.Envelope;
        var flags = s.Flags ?? MessageFlags.None;
        return new MailHeader(folderId, s.UniqueId.Id, IdOf(s), ThreadOf(s), env?.From.Mailboxes.FirstOrDefault() is { } sender ? Address(sender) : "", env?.Subject ?? "",
            env?.Date ?? s.InternalDate ?? default, Snippet(s.PreviewText), flags.HasFlag(MessageFlags.Seen), flags.HasFlag(MessageFlags.Flagged),
            attachments ?? s.Attachments?.Any() == true, s.Size ?? 0, s.InternalDate,
            // the recipients, one a line: what Mail suggests addresses from (never shown in a list)
            env is null ? "" : string.Join('\n', env.To.Mailboxes.Concat(env.Cc.Mailboxes).Take(20).Select(Address)));
    }

    private async Task<List<MailHeader>> FetchHeadersAsync(IMailFolder f, IList<UniqueId> uids, CancellationToken ct)
    {
        if (uids.Count == 0) return [];
        var summaries = await f.FetchAsync(uids, new FetchRequest(Items()), ct);
        return summaries.OrderBy(s => s.UniqueId.Id).Select(s => ToHeader(f.FullName, s)).ToList();
    }

    /// <summary>The mails with a UID above <paramref name="sinceUid"/>, oldest first, at most <paramref name="max"/> (the next round goes on from the last one).</summary>
    public Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct) => Guard<IReadOnlyList<MailHeader>>(async () =>
    {
        if (max <= 0 || sinceUid == uint.MaxValue) return [];
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        if (f.Count == 0) return [];
        // "n:*" always includes the newest mail even when its UID is below n, so the UIDs are filtered again
        var found = await f.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(sinceUid + 1), UniqueId.MaxValue)), ct);
        var uids = found.Where(u => u.Id > sinceUid).OrderBy(u => u.Id).Take(max).ToList();
        return await FetchHeadersAsync(f, uids, ct);
    });

    public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Guard<IReadOnlyDictionary<uint, DateTimeOffset>>(async () =>
    {
        var found = new Dictionary<uint, DateTimeOffset>();
        if (uids.Count == 0) return found;
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var summaries = await f.FetchAsync(uids.Select(u => new UniqueId(u)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate), ct);
        foreach (var s in summaries)
            if (s.InternalDate is { } at) found[s.UniqueId.Id] = at;
        return found;
    });

    /// <summary>The newest <paramref name="max"/> mails with a UID below <paramref name="beforeUid"/>, oldest first.</summary>
    public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct) => Guard<IReadOnlyList<MailHeader>>(async () =>
    {
        if (max <= 0 || beforeUid <= 1) return [];
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        if (f.Count == 0) return [];
        var top = beforeUid == uint.MaxValue ? UniqueId.MaxValue : new UniqueId(beforeUid - 1);
        var found = await f.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(1), top)), ct);
        var uids = found.Where(u => u.Id < beforeUid).OrderByDescending(u => u.Id).Take(max).ToList();
        return await FetchHeadersAsync(f, uids, ct);
    });

    /// <summary>
    /// With Gmail its search for message ids (OR-ed, 20 in a command). A server with OBJECTID alone has no search for an EMAILID in MailKit, so the ids of the whole folder are fetched. Without either the ids are the made ones
    /// (<see cref="DerivedId"/>): the mails of their days are asked for.
    /// </summary>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct) => Guard<IReadOnlyDictionary<string, IReadOnlyList<uint>>>(async () =>
    {
        var found = new Dictionary<string, SortedSet<uint>>(StringComparer.Ordinal);
        var wanted = gmailIds.Where(i => i.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return new Dictionary<string, IReadOnlyList<uint>>();
        var selected = (await FolderAsync(folderId, ct)).IsOpen;
        await LookAsync(await OpenAsync(folderId, FolderAccess.ReadOnly, ct));
        // a kept connection may still hold the folder as it was before it got new numbers: selected anew, asked once more
        if (found.Count == 0 && selected)
        {
            var old = await FolderAsync(folderId, ct);
            try { await old.CloseAsync(false, ct); }
            catch (Exception e) when (e is ImapCommandException or FolderNotOpenException) { }
            await LookAsync(await OpenAsync(folderId, FolderAccess.ReadOnly, ct));
        }
        return found.ToDictionary(f => f.Key, f => (IReadOnlyList<uint>)[.. f.Value], StringComparer.Ordinal);

        async Task LookAsync(IMailFolder f)
        {
            IList<IMessageSummary> summaries;
            if (!_gmail && !_objectId) { await FindDerivedAsync(f, wanted, found, ct); return; }
            if (_gmail)
            {
                var numbers = wanted.Select(i => ulong.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).Where(n => n != 0);
                var hits = new List<UniqueId>();
                foreach (var group in numbers.Chunk(20))
                    hits.AddRange(await f.SearchAsync(group.Select<ulong, SearchQuery>(SearchQuery.GMailMessageId).Aggregate((a, b) => a.Or(b)), ct));
                if (hits.Count == 0) return;
                summaries = await f.FetchAsync(hits, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailMessageId), ct);
            }
            else if (f.Count == 0) return;
            else summaries = await f.FetchAsync(0, -1, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.EmailId), ct);
            foreach (var s in summaries)
                if (IdOf(s) is var id && wanted.Contains(id)) Note(found, id, s.UniqueId.Id);
        }
    });

    public Task<FolderMarks> MarksAsync(string folderId, CancellationToken ct) => Guard(async () =>
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var unseen = await f.SearchAsync(SearchQuery.NotSeen, ct);
        var starred = await f.SearchAsync(SearchQuery.Flagged, ct);
        return new FolderMarks(f.UidValidity, [.. unseen.Select(u => u.Id)], [.. starred.Select(u => u.Id)]);
    });

    public Task<FolderHits> UnsubscribableAsync(string folderId, uint fromUid, uint toUid, CancellationToken ct) => Guard(async () =>
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        if (f.Count == 0 || fromUid > toUid) return new FolderHits(f.UidValidity, []);
        // an empty text means "has this header at all" (RFC 3501, SEARCH HEADER)
        var found = await f.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(fromUid), new UniqueId(toUid))).And(SearchQuery.HeaderContains("List-Unsubscribe", "")), ct);
        return new FolderHits(f.UidValidity, [.. found.Select(u => u.Id)]);
    });

    public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => Guard(async () =>
    {
        var all = await AllFoldersAsync(ct);
        var made = await _imap.GetFolder(_imap.PersonalNamespaces[0]).CreateAsync(name, true, ct)
            ?? throw new MailServerException("mail.failed", "The mail server did not create the folder.");
        all.Add(made);
        _roles![made.FullName] = "label";
        return new MailFolder(made.FullName, made.Name, "label", 0);
    });

    public Task<ListHeaders> ListHeadersAsync(string folderId, uint uid, CancellationToken ct) => Guard(async () =>
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var found = await f.FetchAsync([new UniqueId(uid)], new FetchRequest(MessageSummaryItems.UniqueId, ["List-Unsubscribe", "List-Unsubscribe-Post", "Authentication-Results"]), ct);
        var headers = found.FirstOrDefault()?.Headers;
        // the list of headers answers the first of a name, which is the topmost
        return new ListHeaders(headers?["List-Unsubscribe"], headers?["List-Unsubscribe-Post"], Trusted ? headers?["Authentication-Results"] : null);
    });

    public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Guard<IReadOnlyList<MailHeader>>(async () =>
    {
        if (uids.Count == 0) return [];
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        return await FetchHeadersAsync(f, uids.Select(u => new UniqueId(u)).ToList(), ct);
    });

    // ---- Gmail's labels ----

    public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Guard<IReadOnlyDictionary<uint, IReadOnlyList<string>>>(async () =>
    {
        var found = new Dictionary<uint, IReadOnlyList<string>>();
        if (!_gmail || uids.Count == 0) return found;
        await AllFoldersAsync(ct);
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var own = _roles!.GetValueOrDefault(f.FullName) switch { "inbox" => "\\Inbox", "important" => "\\Important", "label" => f.FullName, _ => null };
        var summaries = await f.FetchAsync(uids.Select(u => new UniqueId(u)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailLabels), ct);
        foreach (var s in summaries)
        {
            var labels = new List<string>(s.GMailLabels ?? []);
            if (own is not null && !labels.Contains(own)) labels.Add(own);
            found[s.UniqueId.Id] = labels;
        }
        return found;
    });

    public Task AddLabelsAsync(string folderId, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => Guard(async () =>
    {
        if (!_gmail || uids.Count == 0 || labels.Count == 0) return;
        var f = await OpenAsync(folderId, FolderAccess.ReadWrite, ct);
        await f.StoreAsync(uids.Select(u => new UniqueId(u)).ToList(), new StoreLabelsRequest(StoreAction.Add, labels) { Silent = true }, ct);
    });

    // ---- search ----

    /// <summary>Gmail's search (X-GM-RAW) over all mail when the server has it; else a plain IMAP search of subject, sender, recipient and text in every folder but the trash. Newest first.</summary>
    public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null) => Guard<IReadOnlyList<MailHeader>>(async () =>
    {
        if (max <= 0 || string.IsNullOrWhiteSpace(query)) return [];
        var all = await AllFoldersAsync(ct);
        var results = new List<MailHeader>();
        if (_gmail)
        {
            var home = all.FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == "all") ?? all.First(f => _roles!.GetValueOrDefault(f.FullName) == "inbox");
            return await SearchFolderAsync(home, Within(SearchQuery.GMailRawSearch(query), days), max, ct);
        }
        var plain = Within(SearchQuery.SubjectContains(query).Or(SearchQuery.FromContains(query)).Or(SearchQuery.ToContains(query)).Or(SearchQuery.BodyContains(query)), days);
        foreach (var f in all.Where(f => _roles!.GetValueOrDefault(f.FullName) is { } role && role is not ("trash" or "all")))
            results.AddRange(await SearchFolderAsync(f, plain, max, ct));
        return results.OrderByDescending(h => h.Arrived ?? h.Date).Take(max).ToList();
    });

    /// <summary>The hits of a search by their ids alone, so only what Mail's copy does not hold is fetched. The filters are part of Gmail's own question, so the newest hits are hits that fit.</summary>
    public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => Guard<IReadOnlyList<SearchHit>>(async () =>
    {
        if (max <= 0 || string.IsNullOrWhiteSpace(query)) return [];
        if (!_gmail) return [.. (await SearchAsync(query, max, ct, filter.Days)).Select(h => new SearchHit(h.FolderId, h.Uid, h.GmailId))];
        var all = await AllFoldersAsync(ct);
        var home = all.FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == "all") ?? all.First(f => _roles!.GetValueOrDefault(f.FullName) == "inbox");
        var folder = await OpenAsync(home.FullName, FolderAccess.ReadOnly, ct);
        var found = await folder.SearchAsync(SearchQuery.GMailRawSearch(filter.Added(query)), ct);
        var newest = found.OrderByDescending(u => u.Id).Take(max).ToList();
        if (newest.Count == 0) return [];
        var ids = await folder.FetchAsync(newest, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailMessageId), ct);
        return [.. ids.OrderByDescending(s => s.UniqueId.Id).Select(s => new SearchHit(folder.FullName, s.UniqueId.Id, IdOf(s)))];
    });

    // SINCE and BEFORE compare the server's own day of the arrival, so a day is added at each end: the caller cuts exactly
    private static SearchQuery Within(SearchQuery query, SearchDays? days)
    {
        if (days?.From is { } from) query = query.And(SearchQuery.DeliveredAfter(from.AddDays(-1).ToDateTime(TimeOnly.MinValue)));
        if (days?.To is { } to) query = query.And(SearchQuery.DeliveredBefore(to.AddDays(2).ToDateTime(TimeOnly.MinValue)));
        return query;
    }

    private async Task<List<MailHeader>> SearchFolderAsync(IMailFolder f, SearchQuery query, int max, CancellationToken ct)
    {
        if (!f.IsOpen || f.Access != FolderAccess.ReadOnly) await f.OpenAsync(FolderAccess.ReadOnly, ct);
        var found = await f.SearchAsync(query, ct);
        var newest = found.OrderByDescending(u => u.Id).Take(max).ToList();
        return (await FetchHeadersAsync(f, newest, ct)).OrderByDescending(h => h.Arrived ?? h.Date).ToList();
    }

    // ---- one mail ----

    private static string PartName(BodyPartBasic p) => p.FileName ?? p.ContentType.Name ?? "attachment";

    /// <summary>The whole mail. With <paramref name="markSeen"/> false the folder is opened read-only (EXAMINE) and the mail is fetched with BODY.PEEK, so it stays unread (DECISIONS 8).</summary>
    public Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct) => Guard(async () =>
    {
        var f = await OpenAsync(folderId, markSeen ? FolderAccess.ReadWrite : FolderAccess.ReadOnly, ct);
        var id = new UniqueId(uid);
        var summary = (await f.FetchAsync(new List<UniqueId> { id }, new FetchRequest(Items()), ct)).FirstOrDefault()
            ?? throw new MailServerException("mail.message_missing", "The mail does not exist on the mail server (any more).");
        var message = await f.GetMessageAsync(id, ct);
        var header = ToHeader(f.FullName, summary);
        if (markSeen && !header.Seen)
        {
            await f.StoreAsync(new List<UniqueId> { id }, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen) { Silent = true }, ct);
            header = header with { Seen = true };
        }
        var attachments = (summary.Attachments ?? []).Select(p => new MailAttachment(p.PartSpecifier, PartName(p), p.ContentType.MimeType, p.Octets)).ToList();
        return new MailBody(header, message.To.Mailboxes.Select(Address).ToList(), message.Cc.Mailboxes.Select(Address).ToList(), message.TextBody, message.HtmlBody, attachments, message.ReplyTo.Mailboxes.Select(Address).ToList(), message.MessageId, message.References.ToList(), message.InReplyTo);
    });

    public Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct) => Guard(async () =>
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var id = new UniqueId(uid);
        var summary = (await f.FetchAsync(new List<UniqueId> { id }, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct)).FirstOrDefault();
        var part = summary?.BodyParts.FirstOrDefault(p => p.PartSpecifier == partId)
            ?? throw new MailServerException("mail.message_missing", "The attachment does not exist on the mail server (any more).");
        var entity = await f.GetBodyPartAsync(id, part, ct);
        var data = new MemoryStream();
        if (entity is MimePart { Content: { } content }) await content.DecodeToAsync(data, ct);
        else await entity.WriteToAsync(data, ct);
        data.Position = 0;
        return (Stream)data;
    });

    // ---- changes ----

    public Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct) => Guard(async () =>
    {
        if (uids.Count == 0) return;
        var source = await OpenAsync(folderId, FolderAccess.ReadWrite, ct);
        var target = await FolderAsync(targetFolderId, ct);
        await source.MoveToAsync(uids.Select(u => new UniqueId(u)).ToList(), new MoveRequest(target), ct);
    });

    public Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => Guard(async () =>
    {
        if (uids.Count == 0 || (seen is null && starred is null)) return;
        var f = await OpenAsync(folderId, FolderAccess.ReadWrite, ct);
        var ids = uids.Select(u => new UniqueId(u)).ToList();
        if (seen is { } s) await f.StoreAsync(ids, new StoreFlagsRequest(s ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen) { Silent = true }, ct);
        if (starred is { } st) await f.StoreAsync(ids, new StoreFlagsRequest(st ? StoreAction.Add : StoreAction.Remove, MessageFlags.Flagged) { Silent = true }, ct);
    });

    public Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => Guard(async () =>
    {
        if (uids.Count == 0) return;
        var f = await OpenAsync(folderId, FolderAccess.ReadWrite, ct);
        var ids = uids.Select(u => new UniqueId(u)).ToList();
        await f.StoreAsync(ids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, ct);
        await f.ExpungeAsync(ids, ct);
    });

    private static MailboxAddress Parse(string address)
    {
        try { return MailboxAddress.Parse(address); }
        catch (FormatException e) { throw new MailServerException("mail.address_invalid", "An address is not valid.", e); }
    }

    /// <summary>The message as it is written: from the connected address, the text, the files, and the reply headers. The Bcc stays in the message for the draft; the SMTP client leaves it out when it sends.</summary>
    private MimeMessage Build(OutgoingMail mail)
    {
        var message = new MimeMessage();
        message.From.Add(Parse(_account.Address));
        foreach (var a in mail.To) message.To.Add(Parse(a));
        foreach (var a in mail.Cc) message.Cc.Add(Parse(a));
        foreach (var a in mail.Bcc) message.Bcc.Add(Parse(a));
        message.Subject = mail.Subject;
        message.Date = DateTimeOffset.Now;
        message.MessageId = mail.MessageId ?? MimeUtils.GenerateMessageId();
        if (ThreadIds.Clean(mail.InReplyTo) is { } answered)
        {
            message.InReplyTo = answered;
            // the conversation so far; a mail kept before it had a list still names what it answers
            foreach (var id in ThreadIds.Cut(mail.References is { Count: > 0 } all ? all : [answered])) message.References.Add(id);
        }
        var body = new BodyBuilder { TextBody = mail.Text };
        foreach (var file in mail.Files) body.Attachments.Add(file.Name, file.Data, ContentType.Parse(file.ContentType));
        message.Body = body.ToMessageBody();
        return message;
    }

    /// <summary>The folder with this part; made (at the top of the person's folders, under this name) when the mailbox has none.</summary>
    private async Task<IMailFolder> RoleFolderAsync(string role, string name, CancellationToken ct)
    {
        var all = await AllFoldersAsync(ct);
        if (all.FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == role) is { } known) return known;
        var made = await _imap.GetFolder(_imap.PersonalNamespaces[0]).CreateAsync(name, true, ct)
            ?? throw new MailServerException("mail.failed", "The mail server did not create the folder.");
        all.Add(made);
        _roles![made.FullName] = role;
        return made;
    }

    /// <summary>Appends the draft to the drafts folder (made when the mailbox has none) and returns its UID.</summary>
    public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) => Guard(async () =>
    {
        var message = Build(mail);
        var drafts = await RoleFolderAsync("drafts", "Drafts", ct);
        var uid = await drafts.AppendAsync(new AppendRequest(message, MessageFlags.Draft | MessageFlags.Seen), ct);
        if (uid is { } known) return known.Id;
        // a server without UIDPLUS does not say where it put the mail: find it by its Message-Id
        await drafts.OpenAsync(FolderAccess.ReadOnly, ct);
        var messageId = message.MessageId ?? throw new MailServerException("mail.failed", "The draft was saved, but the mail server did not say where.");
        var found = await drafts.SearchAsync(SearchQuery.HeaderContains("Message-Id", messageId), ct);
        return found.Count > 0 ? found.Max(u => u.Id) : throw new MailServerException("mail.failed", "The draft was saved, but the mail server did not say where.");
    });

    /// <summary>
    /// The copy of a mail that was sent, put into the sent folder (made when the mailbox has none), read. Gmail files what it sends itself, so there nothing is done; so is a server that filed it by itself already
    /// (it is asked by the Message-ID first).
    /// </summary>
    public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => Guard(async () =>
    {
        if (_gmail) return;
        var message = Build(mail);
        var sent = await RoleFolderAsync("sent", "Sent", ct);
        if (mail.MessageId is { Length: > 0 } id)
        {
            await sent.OpenAsync(FolderAccess.ReadOnly, ct);
            if ((await sent.SearchAsync(SearchQuery.HeaderContains("Message-Id", id), ct)).Count > 0) return;
        }
        await sent.AppendAsync(new AppendRequest(message, MessageFlags.Seen), ct);
    });

    /// <summary>Connects to the account's outgoing server and signs in with the same name and password as for the incoming one; the connection goes through the outside-address check.</summary>
    private static async Task SignInAsync(SmtpClient smtp, MailAccount account, string password, MailServerOptions? options, CancellationToken ct)
    {
        if (options?.ServerCertificateValidation is { } check) smtp.ServerCertificateValidationCallback = check;
        var stream = await Outbound.ConnectAsync(account.SmtpHost, account.SmtpPort, options?.Outbound ?? new OutboundRules(), ct);
        await smtp.ConnectAsync(stream, account.SmtpHost, account.SmtpPort, Encrypted(account.SmtpSecurity), ct);
        await smtp.AuthenticateAsync(account.Login, password, ct);
    }

    /// <summary>For "Prüfen": signs in at the outgoing server and leaves, nothing is sent. A fault has a code that begins with <c>mail.out_</c>.</summary>
    public static async Task CheckOutgoingAsync(MailAccount account, string password, MailServerOptions? options, CancellationToken ct)
    {
        using var smtp = new SmtpClient { Timeout = Timeout };
        try
        {
            await SignInAsync(smtp, account, password, options, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var fault = Connecting(e, !smtp.IsSecure);
            throw new MailServerException("mail.out_" + fault.Code["mail.".Length..], fault.Message, fault.InnerException);
        }
        try { await smtp.DisconnectAsync(true, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { /* signed in, which is what was asked */ }
    }

    /// <summary>
    /// Sends by SMTP, encrypted, with the same sign-in name and password as for IMAP. A failure is a <see cref="MailSendException"/> (which side of the hand-over it happened on matters); once the server has taken the mail
    /// nothing after it, not even a failed goodbye, is a failure.
    /// </summary>
    public async Task SendAsync(OutgoingMail mail, CancellationToken ct)
    {
        MimeMessage message;
        try { message = Build(mail); }
        catch (MailServerException e) { throw new MailSendException(SendFault.Final, SendReason.Address, e); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new MailSendException(SendFault.Final, SendReason.Broken, e); }
        if (message.To.Count + message.Cc.Count + message.Bcc.Count == 0) throw new MailSendException(SendFault.Final, SendReason.Address);
        using var smtp = new SmtpClient { Timeout = Timeout };
        try
        {
            await SignInAsync(smtp, _account, _password ?? throw new MailServerException("mail.failed", "This connection cannot send."), _options, ct);
        }
        // also the time limit of the connection itself: nothing was handed over, so it is not "nobody knows"
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw MailSendException.BeforeHandOver(e); }
        try { await smtp.SendAsync(new SendRequest(message), ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw MailSendException.DuringHandOver(e); }
        try { await smtp.DisconnectAsync(true, ct); }
        catch (Exception) { /* the server has the mail */ }
    }

    /// <summary>Gmail files every mail it took under all mail, so it is asked there by the Message-ID; another server is asked for the header in its sent folder, where only what Mail or the server put there stands.</summary>
    public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => Guard(async () =>
    {
        var all = await AllFoldersAsync(ct);
        var role = _gmail ? "all" : "sent";
        var home = all.FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == role);
        if (home is null)
        {
            if (!_gmail) return false;          // nothing was ever filed here
            throw new MailServerException("mail.folder_missing", "The folder of the sent mail does not exist on the mail server.");
        }
        await home.OpenAsync(FolderAccess.ReadOnly, ct);
        var found = await home.SearchAsync(_gmail ? SearchQuery.GMailRawSearch("rfc822msgid:" + messageId) : SearchQuery.HeaderContains("Message-Id", messageId), ct);
        return found.Count > 0;
    });

    public async ValueTask DisposeAsync()
    {
        // closing is a courtesy: a connection that is already gone must not turn a finished request into a failure
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));          // a server that does not answer the goodbye is left
        try { if (_imap.IsConnected) await _imap.DisconnectAsync(true, limit.Token); }
        catch (Exception) { }
        _imap.Dispose();
    }
}
