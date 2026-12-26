using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail.Tests.Fakes;

/// <summary>One made-up mail of the test server. <see cref="Labels"/> are the folders it shows in besides All Mail; trash and spam take it out of All Mail.</summary>
public sealed class GmailMail
{
    public required ulong MsgId { get; init; }
    public required ulong ThreadId { get; init; }
    public required string From { get; init; }
    public required string Subject { get; init; }
    /// <summary>The Authentication-Results headers as they stand in the mail, the topmost first; none: no header.</summary>
    public IReadOnlyList<string> Authentication { get; set; } = [];
    /// <summary>The References header as it stands in the mail, with brackets; none: no header.</summary>
    public string? References { get; set; }
    public required string Text { get; init; }
    public string? Html { get; init; }
    /// <summary>A file of this many bytes beside the text; 0: none.</summary>
    public int FileBytes { get; init; }
    public required DateTimeOffset Arrived { get; init; }
    public bool Seen { get; set; }
    public bool Starred { get; set; }
    public bool Deleted { get; set; }
    public HashSet<string> Labels { get; } = [];
}

/// <summary>A folder with its own UIDs.</summary>
public sealed class GmailFolder(string name, string attributes)
{
    public string Name { get; } = name;
    public string Attributes { get; } = attributes;
    public uint Validity { get; set; } = 7;
    public SortedDictionary<uint, GmailMail> Mails { get; } = [];
    public Dictionary<ulong, uint> Uids { get; } = [];
    public uint Next = 1;

    public uint Add(GmailMail mail)
    {
        if (Uids.TryGetValue(mail.MsgId, out var known)) return known;
        var uid = Next++;
        Mails[uid] = mail;
        Uids[mail.MsgId] = uid;
        return uid;
    }

    public void Remove(uint uid)
    {
        if (Mails.Remove(uid, out var mail)) Uids.Remove(mail.MsgId);
    }
}

/// <summary>One account of the server.</summary>
public sealed class GmailBox
{
    public const string All = "[Gmail]/All Mail", Sent = "[Gmail]/Sent Mail", Trash = "[Gmail]/Trash", Spam = "[Gmail]/Spam", Drafts = "[Gmail]/Drafts", Starred = "[Gmail]/Starred", Important = "[Gmail]/Important";

    public Dictionary<string, GmailFolder> Folders { get; } = new(StringComparer.Ordinal);
    public List<GmailMail> Mails { get; } = [];
    private ulong _next;

    public GmailBox(ulong first) => _next = first;

    private void Folder(string name, string attributes = "\\HasNoChildren") => Folders[name] = new GmailFolder(name, attributes);

    /// <summary>The folders of a Gmail account, the system ones and nested labels until there are <paramref name="count"/> that can be listed.</summary>
    public void MakeFolders(int count)
    {
        Folder("INBOX");
        Folder("[Gmail]", "\\HasChildren \\Noselect");
        Folder(All, "\\All \\HasNoChildren");
        Folder(Drafts, "\\Drafts \\HasNoChildren");
        Folder(Sent, "\\Sent \\HasNoChildren");
        Folder(Trash, "\\Trash \\HasNoChildren");
        Folder(Spam, "\\Junk \\HasNoChildren");
        Folder(Starred, "\\Flagged \\HasNoChildren");
        Folder(Important, "\\Important \\HasNoChildren");
        for (var i = 0; Folders.Count < count; i++)
        {
            var group = "Label" + i / 4;
            if (!Folders.ContainsKey(group)) Folder(group, "\\HasChildren");
            if (Folders.Count < count) Folder(group + "/Sub" + i % 4);
        }
    }

    public GmailMail Add(string folder, string from, string subject, string text, ulong thread = 0, bool seen = true, bool starred = false, string? html = null, int fileBytes = 0, DateTimeOffset? arrived = null)
    {
        var id = ++_next;
        var mail = new GmailMail
        {
            MsgId = id, ThreadId = thread == 0 ? id : thread, From = from, Subject = subject, Text = text, Html = html, FileBytes = fileBytes,
            Arrived = arrived ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(Mails.Count), Seen = seen, Starred = starred,
        };
        Mails.Add(mail);
        if (folder != All) { mail.Labels.Add(folder); Folders[folder].Add(mail); }
        if (folder is not (Trash or Spam)) Folders[All].Add(mail);
        if (starred) Folders[Starred].Add(mail);
        return mail;
    }

    /// <summary><paramref name="count"/> made-up mails spread over the folders: about a fifth in the inbox, the rest in labels, sent or only in All Mail.</summary>
    public void Fill(int count)
    {
        var labels = Folders.Values.Where(f => !f.Name.StartsWith("[Gmail]", StringComparison.Ordinal) && f.Name != "INBOX").Select(f => f.Name).ToArray();
        for (var i = 0; i < count; i++)
        {
            var folder = (i % 10) switch { 0 or 1 => "INBOX", 2 => Sent, 3 => All, _ => labels[i % labels.Length] };
            Add(folder, $"Sender {i % 500} <sender{i % 500}@example.com>", $"Note {i} about topic{i % 97}", $"The words of mail {i} about topic{i % 97}. " + (i % 1000 == 7 ? "needle " : "") + "Kind regards.",
                seen: i % 13 != 0, starred: i % 211 == 0);
        }
    }
}

/// <summary>
/// A small IMAP server in the test process that speaks what <c>MailKitServer</c> uses, with Gmail's extensions (X-GM-EXT-1), over TLS with a certificate made for the test. It waits <see cref="CommandDelay"/>
/// before it answers a command and <see cref="SignInDelay"/> more for a sign-in, counts sign-ins and commands, and can drop every open connection. Made-up mail only.
/// </summary>
public sealed partial class GmailImap : IAsyncDisposable
{
    public const string Password = "throwaway-app-password";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate = MakeCertificate();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpClient> _open = [];
    private readonly Task _accepting;
    private int _signIns, _commands;

    public Dictionary<string, GmailBox> Boxes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan CommandDelay { get; set; }
    public TimeSpan SignInDelay { get; set; }
    /// <summary>Accounts whose commands are answered only after this (a slow account beside fast ones).</summary>
    public Dictionary<string, TimeSpan> SlowAccounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Port { get; }
    public int SignIns => Volatile.Read(ref _signIns);
    public int Commands => Volatile.Read(ref _commands);
    public int Open { get { lock (_open) return _open.Count; } }
    /// <summary>Every command as it came, without the sign-in's secret; for a failing test.</summary>
    public List<string> Log { get; } = [];

    public GmailImap()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = Task.Run(AcceptAsync);
    }

    public void Reset() { Interlocked.Exchange(ref _signIns, 0); Interlocked.Exchange(ref _commands, 0); lock (Log) Log.Clear(); }

    /// <summary>A new account with folders and no mail.</summary>
    public GmailBox Account(string address, int folders = 12)
    {
        var box = new GmailBox((ulong)(Boxes.Count + 1) * 1_000_000_000UL);
        box.MakeFolders(folders);
        Boxes[address] = box;
        return box;
    }

    /// <summary>Closes every open connection without a word, as a network does.</summary>
    public void DropConnections()
    {
        lock (_open)
        {
            foreach (var c in _open) c.Client.Close(0);
            _open.Clear();
        }
    }

    private static X509Certificate2 MakeCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                client.NoDelay = true;
                lock (_open) _open.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        DropConnections();
        await _accepting;
        _certificate.Dispose();
    }

    private sealed class Session
    {
        public GmailBox? Box;
        public string User = "";
        public GmailFolder? Selected;
        public bool ReadOnly;
        public List<uint> Seqs = [];          // the UIDs as this connection numbers them
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
            var input = new Reader(tls);
            var session = new Session();
            await SendAsync(tls, "* OK ready\r\n"u8.ToArray());
            while (await input.CommandAsync(_stop.Token) is { } line)
            {
                var space = line.IndexOf(' ');
                if (space < 0) continue;
                var tag = line[..space];
                var rest = line[(space + 1)..];
                var verb = rest.Split(' ')[0].ToUpperInvariant();
                if (verb == "UID") verb = "UID " + rest.Split(' ')[1].ToUpperInvariant();
                Interlocked.Increment(ref _commands);
                lock (Log) Log.Add(verb is "AUTHENTICATE" or "LOGIN" ? verb : rest);
                var wait = CommandDelay + (verb is "AUTHENTICATE" or "LOGIN" ? SignInDelay : TimeSpan.Zero) + SlowAccounts.GetValueOrDefault(session.User);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _stop.Token);
                var output = new MemoryStream();
                switch (verb)
                {
                    case "CAPABILITY":
                        Line(output, "* CAPABILITY IMAP4rev1 LITERAL+ SASL-IR AUTH=PLAIN NAMESPACE UIDPLUS MOVE IDLE UNSELECT CHILDREN SPECIAL-USE X-GM-EXT-1");
                        break;
                    case "AUTHENTICATE":
                    {
                        var parts = rest.Split(' ');
                        var answer = parts.Length > 2 ? parts[2] : null;
                        if (answer is null) { await SendAsync(tls, "+ \r\n"u8.ToArray()); answer = await input.LineAsync(_stop.Token); }
                        var told = Encoding.UTF8.GetString(Convert.FromBase64String(answer!)).Split('\0');
                        if (!SignIn(session, told[1], told[2])) { await SendAsync(tls, Encoding.ASCII.GetBytes(tag + " NO [AUTHENTICATIONFAILED] Invalid credentials\r\n")); continue; }
                        break;
                    }
                    case "LOGIN":
                    {
                        var args = Tokens(rest[6..]);
                        if (!SignIn(session, args[0], args[1])) { await SendAsync(tls, Encoding.ASCII.GetBytes(tag + " NO Invalid credentials\r\n")); continue; }
                        break;
                    }
                    case "NAMESPACE": Line(output, "* NAMESPACE ((\"\" \"/\")) NIL NIL"); break;
                    case "LIST": List(session, rest, output); break;
                    case "STATUS": Status(session, rest, output); break;
                    case "SELECT" or "EXAMINE": Select(session, Tokens(rest)[1], verb == "EXAMINE", output); break;
                    case "CLOSE" or "UNSELECT": session.Selected = null; break;
                    case "NOOP" or "CHECK": Refresh(session, output); break;
                    case "IDLE":
                        await SendAsync(tls, "+ idling\r\n"u8.ToArray());
                        await input.LineAsync(_stop.Token);
                        break;
                    case "LOGOUT": Line(output, "* BYE"); break;
                    case "UID FETCH": Refresh(session, output); Fetch(session, rest[10..], byUid: true, output); break;
                    case "FETCH": Refresh(session, output); Fetch(session, rest[6..], byUid: false, output); break;
                    case "UID SEARCH": Refresh(session, output); Search(session, rest[11..], byUid: true, output); break;
                    case "SEARCH": Refresh(session, output); Search(session, rest[7..], byUid: false, output); break;
                    case "UID STORE": Refresh(session, output); Store(session, rest[10..], output); break;
                    case "UID MOVE": Refresh(session, output); Move(session, rest[9..], output); break;
                    case "UID EXPUNGE" or "EXPUNGE": Expunge(session, output); break;
                    default:
                        await SendAsync(tls, Encoding.ASCII.GetBytes(tag + " BAD unknown command\r\n"));
                        continue;
                }
                var mode = verb is "SELECT" ? " [READ-WRITE]" : verb is "EXAMINE" ? " [READ-ONLY]" : "";
                Line(output, tag + " OK" + mode + " done");
                await SendAsync(tls, output.ToArray());
                if (verb == "LOGOUT") break;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException or System.Security.Authentication.AuthenticationException) { }
        catch (Exception e) { lock (Log) Log.Add("FAULT " + e.GetType().Name + " " + e.Message); }
        finally
        {
            lock (_open) _open.Remove(client);
            client.Dispose();
        }
    }

    private bool SignIn(Session session, string user, string password)
    {
        if (password != Password || !Boxes.TryGetValue(user, out var box)) return false;
        Interlocked.Increment(ref _signIns);
        (session.Box, session.User) = (box, user);
        return true;
    }

    private Task SendAsync(Stream to, byte[] data) => to.WriteAsync(data, _stop.Token).AsTask();

    private static void Line(MemoryStream output, string text)
    {
        output.Write(Encoding.UTF8.GetBytes(text));
        output.Write("\r\n"u8);
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static void List(Session s, string rest, MemoryStream output)
    {
        var args = Tokens(rest);
        var pattern = args[^1];
        var reference = args[^2];
        // "LIST (RETURN …)" is not offered, so the last two words are the reference and the pattern
        if (pattern.Length == 0) { Line(output, "* LIST (\\Noselect) \"/\" \"\""); return; }
        var regex = new Regex("^" + Regex.Escape(reference + pattern).Replace("\\*", ".*").Replace("%", "[^/]*") + "$", RegexOptions.None, TimeSpan.FromSeconds(1));
        lock (s.Box!)
            foreach (var f in s.Box.Folders.Values.Where(f => regex.IsMatch(f.Name) || (f.Name == "INBOX" && regex.IsMatch("inbox"))))
                Line(output, $"* LIST ({f.Attributes}) \"/\" {Quote(f.Name)}");
    }

    private static void Status(Session s, string rest, MemoryStream output)
    {
        var args = Tokens(rest);
        lock (s.Box!)
        {
            var f = s.Box.Folders[args[1]];
            Line(output, $"* STATUS {Quote(f.Name)} (UNSEEN {f.Mails.Values.Count(m => !m.Seen)} UIDVALIDITY {f.Validity} MESSAGES {f.Mails.Count} UIDNEXT {f.Next})");
        }
    }

    private static void Select(Session s, string name, bool readOnly, MemoryStream output)
    {
        lock (s.Box!)
        {
            var f = s.Box.Folders[name];
            (s.Selected, s.ReadOnly) = (f, readOnly);
            s.Seqs = [.. f.Mails.Keys];
            Line(output, $"* {s.Seqs.Count} EXISTS");
            Line(output, "* 0 RECENT");
            Line(output, "* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
            Line(output, "* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*)] ok");
            Line(output, $"* OK [UIDVALIDITY {f.Validity}] ok");
            Line(output, $"* OK [UIDNEXT {f.Next}] ok");
        }
    }

    // what changed in the open folder since this connection last looked: gone mails, then the new number of mails
    private static void Refresh(Session s, MemoryStream output)
    {
        if (s.Selected is not { } f) return;
        lock (s.Box!)
        {
            for (var i = s.Seqs.Count - 1; i >= 0; i--)
                if (!f.Mails.ContainsKey(s.Seqs[i])) { Line(output, $"* {i + 1} EXPUNGE"); s.Seqs.RemoveAt(i); }
            var more = f.Mails.Keys.Where(u => s.Seqs.Count == 0 || u > s.Seqs[^1]).ToList();
            if (more.Count == 0) return;
            s.Seqs.AddRange(more);
            Line(output, $"* {s.Seqs.Count} EXISTS");
        }
    }

    // ---- the set of a FETCH, STORE or MOVE ----
    private static List<uint> Set(Session s, string set, bool byUid)
    {
        var known = s.Seqs;
        var max = known.Count == 0 ? 0 : byUid ? known[^1] : (uint)known.Count;
        var found = new List<uint>();
        foreach (var range in set.Split(','))
        {
            var ends = range.Split(':').Select(x => x == "*" ? max : uint.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            var (from, to) = (Math.Min(ends[0], ends[^1]), Math.Max(ends[0], ends[^1]));
            if (byUid)
            {
                var at = known.BinarySearch(from);
                for (var i = at < 0 ? ~at : at; i < known.Count && known[i] <= to; i++) found.Add(known[i]);
            }
            else
                for (var i = from; i <= to && i <= known.Count && i > 0; i++) found.Add(known[(int)i - 1]);
        }
        return found;
    }

    private static void Store(Session s, string rest, MemoryStream output)
    {
        var args = Tokens(rest);
        var uids = Set(s, args[0], byUid: true);
        var what = args[1].ToUpperInvariant();
        var values = args[2].Trim('(', ')').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var add = what[0] != '-';
        lock (s.Box!)
            foreach (var uid in uids)
            {
                if (!s.Selected!.Mails.TryGetValue(uid, out var mail)) continue;
                if (what.Contains("X-GM-LABELS")) continue;
                foreach (var v in values)
                    switch (v.ToUpperInvariant())
                    {
                        case "\\SEEN": mail.Seen = add; break;
                        case "\\FLAGGED": mail.Starred = add; break;
                        case "\\DELETED": mail.Deleted = add; break;
                    }
            }
    }

    private static void Move(Session s, string rest, MemoryStream output)
    {
        var args = Tokens(rest);
        lock (s.Box!)
        {
            var from = s.Selected!;
            var to = s.Box.Folders[args[1]];
            var moved = new List<(uint Old, uint New)>();
            foreach (var uid in Set(s, args[0], byUid: true))
            {
                if (!from.Mails.TryGetValue(uid, out var mail)) continue;
                moved.Add((uid, to.Add(mail)));
                mail.Labels.Add(to.Name);
                if (from.Name != GmailBox.All) { from.Remove(uid); mail.Labels.Remove(from.Name); }
                if (to.Name is GmailBox.Trash or GmailBox.Spam)
                    foreach (var f in s.Box.Folders.Values.Where(f => f != to))
                        if (f.Uids.TryGetValue(mail.MsgId, out var other)) { f.Remove(other); mail.Labels.Remove(f.Name); }
                if (to.Name is not (GmailBox.Trash or GmailBox.Spam)) s.Box.Folders[GmailBox.All].Add(mail);
            }
            if (moved.Count > 0) Line(output, $"* OK [COPYUID {to.Validity} {string.Join(',', moved.Select(m => m.Old))} {string.Join(',', moved.Select(m => m.New))}] moved");
        }
        Refresh(s, output);
    }

    private static void Expunge(Session s, MemoryStream output)
    {
        lock (s.Box!)
            foreach (var uid in s.Selected!.Mails.Where(m => m.Value.Deleted).Select(m => m.Key).ToList()) s.Selected.Remove(uid);
        Refresh(s, output);
    }

    // ---- SEARCH ----
    private static void Search(Session s, string rest, bool byUid, MemoryStream output)
    {
        var args = Tokens(rest);
        if (args.Count > 1 && args[0].Equals("CHARSET", StringComparison.OrdinalIgnoreCase)) args.RemoveRange(0, 2);
        lock (s.Box!)
        {
            var folder = s.Selected!;
            var tests = new List<Func<uint, GmailMail, bool>>();
            var at = 0;
            while (at < args.Count) tests.Add(Key(s, args, ref at));
            var found = new List<uint>();
            for (var i = 0; i < s.Seqs.Count; i++)
                if (folder.Mails.TryGetValue(s.Seqs[i], out var mail) && tests.All(t => t(s.Seqs[i], mail))) found.Add(byUid ? s.Seqs[i] : (uint)i + 1);
            Line(output, "* SEARCH" + string.Concat(found.Select(u => " " + u.ToString(CultureInfo.InvariantCulture))));
        }
    }

    private static Func<uint, GmailMail, bool> Key(Session s, List<string> args, ref int at)
    {
        var word = args[at++];
        if (word.StartsWith('('))
        {
            var inner = Tokens(word[1..^1]);
            var all = new List<Func<uint, GmailMail, bool>>();
            var i = 0;
            while (i < inner.Count) all.Add(Key(s, inner, ref i));
            return (u, m) => all.All(t => t(u, m));
        }
        switch (word.ToUpperInvariant())
        {
            case "ALL": return (_, _) => true;
            case "UID":
            {
                var set = Set(s, args[at++], byUid: true).ToHashSet();
                return (u, _) => set.Contains(u);
            }
            case "OR":
            {
                var a = Key(s, args, ref at);
                var b = Key(s, args, ref at);
                return (u, m) => a(u, m) || b(u, m);
            }
            case "NOT":
            {
                var a = Key(s, args, ref at);
                return (u, m) => !a(u, m);
            }
            case "X-GM-MSGID": { var id = ulong.Parse(args[at++], CultureInfo.InvariantCulture); return (_, m) => m.MsgId == id; }
            case "X-GM-THRID": { var id = ulong.Parse(args[at++], CultureInfo.InvariantCulture); return (_, m) => m.ThreadId == id; }
            case "X-GM-RAW": return Gmail(args[at++]);
            case "DRAFT": return (_, m) => m.Labels.Contains(GmailBox.Drafts);
            case "UNDRAFT": return (_, m) => !m.Labels.Contains(GmailBox.Drafts);
            case "SEEN": return (_, m) => m.Seen;
            case "UNSEEN": return (_, m) => !m.Seen;
            case "FLAGGED": return (_, m) => m.Starred;
            case "DELETED": return (_, m) => m.Deleted;
            case "UNDELETED": return (_, m) => !m.Deleted;
            case "SINCE": { var day = Day(args[at++]); return (_, m) => m.Arrived.UtcDateTime.Date >= day; }
            case "BEFORE": { var day = Day(args[at++]); return (_, m) => m.Arrived.UtcDateTime.Date < day; }
            case "SUBJECT": { var x = args[at++]; return (_, m) => Has(m.Subject, x); }
            case "FROM": { var x = args[at++]; return (_, m) => Has(m.From, x); }
            case "TO": { at++; return (_, _) => false; }
            case "BODY" or "TEXT": { var x = args[at++]; return (_, m) => Has(m.Text, x); }
            default:
            {
                var set = Set(s, word, byUid: false);
                var uids = set.ToHashSet();
                return (u, _) => uids.Contains(u);
            }
        }
    }

    private static DateTime Day(string s) => DateTime.ParseExact(s, "d-MMM-yyyy", CultureInfo.InvariantCulture);
    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    // Gmail's search words: all terms must hold, "a OR b" one of them, "( … )" a group
    private static Func<uint, GmailMail, bool> Gmail(string query)
    {
        var words = Regex.Matches(query, "\\(|\\)|\"[^\"]*\"|[^\\s()]+", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Value).ToList();
        var at = 0;
        return Group();

        Func<uint, GmailMail, bool> Group()
        {
            var all = new List<Func<uint, GmailMail, bool>>();
            while (at < words.Count && words[at] != ")")
            {
                var one = Term();
                while (at < words.Count - 1 && words[at] == "OR")
                {
                    at++;
                    var (a, b) = (one, Term());
                    one = (u, m) => a(u, m) || b(u, m);
                }
                all.Add(one);
            }
            return (u, m) => all.All(t => t(u, m));
        }

        Func<uint, GmailMail, bool> Term()
        {
            var w = words[at++];
            if (w == "(") { var inner = Group(); at++; return inner; }
            var lower = w.ToLowerInvariant();
            if (lower == "is:unread") return (_, m) => !m.Seen;
            if (lower == "is:starred") return (_, m) => m.Starred;
            if (lower == "has:attachment") return (_, m) => m.FileBytes > 0;
            if (lower.StartsWith("after:", StringComparison.Ordinal)) { var t = When(lower[6..]); return (_, m) => m.Arrived >= t; }
            if (lower.StartsWith("before:", StringComparison.Ordinal)) { var t = When(lower[7..]); return (_, m) => m.Arrived < t; }
            if (lower.StartsWith("in:", StringComparison.Ordinal) || lower.StartsWith("label:", StringComparison.Ordinal))
            {
                var name = w[(w.IndexOf(':') + 1)..];
                return (_, m) => m.Labels.Contains(name, StringComparer.OrdinalIgnoreCase);
            }
            var text = w.Trim('"');
            return (_, m) => Has(m.Subject, text) || Has(m.Text, text) || Has(m.From, text);
        }

        static DateTimeOffset When(string s) => long.TryParse(s, out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
    }

    // ---- reading the command line ----

    /// <summary>The words of a command: quoted strings without their quotes, a bracketed list as one word. A literal was already put in as a quoted string.</summary>
    private static List<string> Tokens(string line)
    {
        var words = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == ' ') { i++; continue; }
            var word = new StringBuilder();
            if (line[i] == '"')
            {
                for (i++; i < line.Length && line[i] != '"'; i++) { if (line[i] == '\\') i++; word.Append(line[i]); }
                i++;
            }
            else
            {
                int depth = 0, square = 0;
                var quoted = false;
                for (; i < line.Length && (depth > 0 || square > 0 || quoted || line[i] != ' '); i++)
                {
                    if (line[i] == '"') quoted = !quoted;
                    else if (!quoted && line[i] == '(') depth++;
                    else if (!quoted && line[i] == ')') depth--;
                    else if (!quoted && line[i] == '[') square++;
                    else if (!quoted && line[i] == ']') square--;
                    word.Append(line[i]);
                }
            }
            words.Add(word.ToString());
        }
        return words;
    }

    private sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _from, _to;

        private async ValueTask<int> ByteAsync(CancellationToken ct)
        {
            if (_from == _to)
            {
                _to = await stream.ReadAsync(_buffer, ct);
                _from = 0;
                if (_to == 0) return -1;
            }
            return _buffer[_from++];
        }

        public async ValueTask<string?> LineAsync(CancellationToken ct)
        {
            var line = new MemoryStream();
            while (true)
            {
                var b = await ByteAsync(ct);
                if (b < 0) return null;
                if (b == '\n') break;
                if (b != '\r') line.WriteByte((byte)b);
            }
            return Encoding.UTF8.GetString(line.ToArray());
        }

        /// <summary>One command with its literals (all sent without waiting: LITERAL+) taken in as quoted strings.</summary>
        public async ValueTask<string?> CommandAsync(CancellationToken ct)
        {
            var command = new StringBuilder();
            while (await LineAsync(ct) is { } line)
            {
                var literal = Regex.Match(line, @"\{(\d+)\+?\}$", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (!literal.Success) return command.Append(line).ToString();
                command.Append(line, 0, literal.Index);
                var data = new byte[int.Parse(literal.Groups[1].Value, CultureInfo.InvariantCulture)];
                for (var i = 0; i < data.Length; i++) data[i] = (byte)await ByteAsync(ct);
                command.Append('"').Append(Encoding.UTF8.GetString(data).Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            }
            return null;
        }
    }
}
