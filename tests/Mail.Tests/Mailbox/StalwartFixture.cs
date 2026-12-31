using Mail.Data.Mailbox;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace Mail.Tests.Mailbox;

/// <summary>One mail as a server holds it, seen by another client.</summary>
public sealed record OnServer(string Folder, uint Uid, string Id, string Subject, MessageFlags Flags);

/// <summary>
/// A Stalwart mail server in a probe container: GreenMail has no lasting mail ids, Stalwart offers OBJECTID (RFC 8474: EMAILID). Image <see cref="Image"/>, pinned by its digest, IMAPS on a random port of
/// 127.0.0.1 with a self-signed certificate (accepted by test code only, as with GreenMail), labelled <c>agent.chat=koordinator-werk</c>, removed with its volumes at the end.
/// The made-up people <c>user1@example.com</c> to <c>userN@example.com</c> have one throwaway password. Without Docker the tests skip; in CI they fail instead (TEST-01).
/// The server's own trash, "Deleted Items", cannot be deleted or remade (NOPERM), so it keeps its UIDVALIDITY for good.
/// </summary>
public sealed class StalwartFixture : IAsyncLifetime
{
    public const string Image = "stalwartlabs/stalwart:v0.15.5@sha256:dcf575db2d53d9ef86d6ced8abe4ba491984659a0f8862cc6079ee7b41c3c568";
    public const string Trash = "Deleted Items";
    private const string Password = GreenMailFixture.Password;
    private const int Users = 20;

    private string? _container;
    private int _next;

    public bool Available { get; private set; }
    public string Why { get; private set; } = "";
    public int ImapPort { get; private set; }

    public void RequireDocker()
    {
        if (!Available && TestDbGuard.InCi(Environment.GetEnvironmentVariable("CI"))) Assert.Fail("Stalwart is not available, and in CI its tests never skip: " + Why);
        Assert.SkipUnless(Available, "Stalwart is not available: " + Why);
    }

    // no spam filter and no web admin (both would be fetched from the internet); "local-keys" lets this file set them
    private static string Config() => $"""
        server.hostname = "mail.example.com"

        [server.listener.imaptls]
        bind = "0.0.0.0:993"
        protocol = "imap"
        tls.implicit = true

        [storage]
        data = "rocksdb"
        blob = "rocksdb"
        fts = "rocksdb"
        lookup = "rocksdb"
        directory = "memory"

        [store.rocksdb]
        type = "rocksdb"
        path = "/opt/stalwart/data"

        [directory.memory]
        type = "memory"

        [tracer.stdout]
        type = "stdout"
        level = "info"
        ansi = false
        enable = true

        [config]
        local-keys = ["store.*", "directory.*", "tracer.*", "server.*", "storage.*", "config.local-keys.*", "spam-filter.*", "webadmin.*", "imap.*"]

        [spam-filter]
        enable = false
        auto-update = false
        resource = "file:///dev/null"

        [webadmin]
        auto-update = false
        resource = "file:///dev/null"

        [imap.rate-limit]
        requests = "100000/1m"
        concurrent = 100

        {string.Concat(Enumerable.Range(1, Users).Select(i => $"""
            [[directory.memory.principals]]
            name = "user{i}@example.com"
            class = "individual"
            secret = "{Password}"
            email = ["user{i}@example.com"]

            """))}
        """;

    public async ValueTask InitializeAsync()
    {
        if (GreenMailFixture.Docker(20, "version", "--format", "{{.Server.Version}}").Code != 0) { Why = "Docker does not answer"; return; }
        var create = GreenMailFixture.Docker(600, "create", "--label", "agent.chat=koordinator-werk", "-p", "127.0.0.1::993", Image);
        if (create.Code != 0) { Why = "the Stalwart container was not made: " + create.Out; return; }
        _container = create.Out.Split('\n').Last().Trim();
        var tree = Directory.CreateTempSubdirectory("stalwart-");
        try
        {
            var etc = tree.CreateSubdirectory("etc");
            await File.WriteAllTextAsync(Path.Combine(etc.FullName, "config.toml"), Config());
            var copy = GreenMailFixture.Docker(60, "cp", tree.FullName + "/.", _container + ":/opt/stalwart/");
            if (copy.Code != 0) { Why = "the configuration was not copied: " + copy.Out; return; }
        }
        finally { tree.Delete(true); }
        var start = GreenMailFixture.Docker(60, "start", _container);
        if (start.Code != 0) { Why = "the Stalwart container did not start: " + start.Out; return; }
        ImapPort = int.Parse(GreenMailFixture.Docker(20, "port", _container, "993").Out.Split('\n')[0].Split(':').Last());
        var until = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var imap = await ConnectAsync("user1@example.com");
                if (!imap.Capabilities.Contains(ImapCapability.ObjectID)) { Why = "the server does not offer OBJECTID"; return; }
                Available = true;
                return;
            }
            catch (Exception) { await Task.Delay(500); }
        }
        Why = "Stalwart did not answer in 90 seconds";
    }

    public ValueTask DisposeAsync()
    {
        if (_container is not null) GreenMailFixture.Docker(60, "rm", "-f", "-v", _container);
        return ValueTask.CompletedTask;
    }

    /// <summary>A person of the server nobody used yet.</summary>
    public string NextAddress()
    {
        var n = Interlocked.Increment(ref _next);
        Assert.True(n <= Users, "the fixture has no more made-up people");
        return $"user{n}@example.com";
    }

    /// <summary>Another mail client of the person.</summary>
    public async Task<ImapClient> ConnectAsync(string address)
    {
        var imap = new ImapClient { ServerCertificateValidationCallback = GreenMailFixture.AcceptAll };
        try
        {
            await imap.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.SslOnConnect);
            await imap.AuthenticateAsync(address, Password);
            return imap;
        }
        catch
        {
            imap.Dispose();
            throw;
        }
    }

    public async Task CreateFoldersAsync(string address, params string[] names)
    {
        using var imap = await ConnectAsync(address);
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        foreach (var name in names) await root.CreateAsync(name, true);
    }

    public async Task AppendAsync(string address, string folder, params string[] subjects)
    {
        using var imap = await ConnectAsync(address);
        var target = await imap.GetFolderAsync(folder);
        foreach (var subject in subjects)
        {
            var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = "text " + subject } };
            message.From.Add(new MailboxAddress("Sender Name", "sender@example.com"));
            message.To.Add(MailboxAddress.Parse(address));
            await target.AppendAsync(new AppendRequest(message));
        }
    }

    private static async Task<List<OnServer>> ReadAsync(IMailFolder f)
    {
        await f.OpenAsync(FolderAccess.ReadOnly);
        var list = f.Count == 0 ? [] : (await f.FetchAsync(0, -1, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.EmailId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags)))
            .Select(s => new OnServer(f.FullName, s.UniqueId.Id, s.EmailId!, s.Envelope?.Subject ?? "", (s.Flags ?? MessageFlags.None) & ~MessageFlags.Recent)).OrderBy(m => m.Uid).ToList();
        await f.CloseAsync(false);
        return list;
    }

    /// <summary>Every mail of the person as the server holds it now, by folder and number.</summary>
    public async Task<List<OnServer>> MailsAsync(string address)
    {
        using var imap = await ConnectAsync(address);
        var all = new List<OnServer>();
        foreach (var f in (await imap.GetFoldersAsync(imap.PersonalNamespaces[0])).OrderBy(f => f.FullName, StringComparer.Ordinal))
            all.AddRange(await ReadAsync(f));
        return all;
    }

    public async Task<uint> ValidityAsync(string address, string folder)
    {
        using var imap = await ConnectAsync(address);
        var f = await imap.GetFolderAsync(folder);
        await f.StatusAsync(StatusItems.UidValidity);
        return f.UidValidity;
    }

    /// <summary>
    /// Renumbers a folder the way it happens to a real mailbox: the mails are moved out, the folder is deleted and made again under the same name, and they are moved back with the last one first. Proves before it
    /// returns what the tests rest on: every mail keeps its EMAILID, every one has another UID, and the folder has another UIDVALIDITY.
    /// </summary>
    public async Task RenumberAsync(string address, string folder)
    {
        var validity = await ValidityAsync(address, folder);
        List<OnServer> before;
        using (var imap = await ConnectAsync(address))
        {
            var root = imap.GetFolder(imap.PersonalNamespaces[0]);
            var old = await imap.GetFolderAsync(folder);
            before = await ReadAsync(old);
            Assert.True(before.Count > 1, "a folder with one mail would give it the same number again");
            var park = await root.CreateAsync("Renumber park", true) ?? throw new InvalidOperationException("The folder was not made.");
            await old.OpenAsync(FolderAccess.ReadWrite);
            await old.MoveToAsync(before.Select(m => new UniqueId(m.Uid)).ToList(), new MoveRequest(park));
            await old.CloseAsync(false);
            await old.DeleteAsync();
            var made = await root.CreateAsync(folder, true) ?? throw new InvalidOperationException("The folder was not made.");
            var parked = (await ReadAsync(park)).ToDictionary(m => m.Id, m => m.Uid);
            await park.OpenAsync(FolderAccess.ReadWrite);
            foreach (var m in before.TakeLast(1).Concat(before.SkipLast(1)))
                await park.MoveToAsync([new UniqueId(parked[m.Id])], new MoveRequest(made));
            await park.CloseAsync(false);
            await park.DeleteAsync();
        }
        var after = (await MailsAsync(address)).Where(m => m.Folder == folder).ToDictionary(m => m.Id);
        Assert.Equal(before.Select(m => m.Id).Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.All(before, m => Assert.Equal(m.Subject, after[m.Id].Subject));
        Assert.All(before, m => Assert.NotEqual(m.Uid, after[m.Id].Uid));
        Assert.NotEqual(validity, await ValidityAsync(address, folder));
    }
}
