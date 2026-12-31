// The pictures of the README and of the store, taken from the real app (dev/screenshots.sh runs this; it needs a PostgreSQL in PICTURES_DB and a Chromium).
// The app is started as it is, with one thing swapped: the mailbox is a stand-in that answers from the made-up mail of dev/pictures-seed.sql, so no mail server is needed.
//   dotnet run dev/pictures.cs -- <repository> <folder for the raw PNGs> <folder with lake-1.jpg to lake-3.jpg>
#:project ../src/Mail/Mail.csproj
#:property PublishAot=false

using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mail;
using Mail.Compose;
using Mail.Data.Mailbox;
using Base.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var (root, raw, photos) = (args[0], args[1], args[2]);
var server = Environment.GetEnvironmentVariable("PICTURES_DB") ?? throw new InvalidOperationException("PICTURES_DB is not set");
const string Alex = "00000000-0000-7000-8000-0000000000f1", Private = "00000000-0000-7000-8000-00000000aa01";
var camp = "/mail/" + Private + "/rcamp5";

await using var browser = await Browser.StartAsync();
foreach (var lang in new[] { "en", "de" })
{
    await using (var admin = NpgsqlDataSource.Create(server + ";Database=postgres"))
        await admin.CreateCommand($"create database pictures_{lang}").ExecuteNonQueryAsync();
    var connection = server + ";Database=pictures_" + lang;
    Environment.SetEnvironmentVariable("BASE_DB", connection);
    Environment.SetEnvironmentVariable("BASE_DATA", Path.Combine(raw, "data-" + lang));
    Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://127.0.0.1:0");
    Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
    Environment.SetEnvironmentVariable("Logging__LogLevel__Default", "Warning");

    await using var db = NpgsqlDataSource.Create(connection);
    var app = MailHost.Build([], b => b.Services.AddSingleton<IMailServerFactory>(new PictureMailboxes(db, photos)));
    await app.StartBaseAsync();
    await db.CreateCommand($"set pictures.lang = '{lang}';\n" + await File.ReadAllTextAsync(Path.Combine(root, "dev", "pictures-seed.sql"))).ExecuteNonQueryAsync();
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    await using (var session = db.CreateCommand($"insert into sessions (hash, user_id, created_at, last_seen, rotated_at, form_token) values ($1, '{Alex}', now(), now(), now() + interval '60 days', $2)"))
    {
        session.Parameters.AddWithValue(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))));
        session.Parameters.AddWithValue(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        await session.ExecuteNonQueryAsync();
    }
    await app.StartAsync();
    var url = app.Urls.First();
    await browser.SignInAsync(url, "mail_sid", token, lang);

    Task Shot(string name, string path, int width, int height, bool dark = false, string? then = null) =>
        browser.ShotAsync(url + path, width, height, dark, then, Path.Combine(raw, lang + "-" + name + ".png"));

    await Shot("inbox", camp, 1440, 900);
    await Shot("conversation-phone", camp, 390, 844);
    await Shot("inbox-phone-dark", "/", 390, 844, dark: true);
    await Shot("inbox-dark", camp, 1440, 900, dark: true);
    await Shot("tidy", "/tidy", 1440, 900);
    await Shot("vouchers", "/coupons", 1440, 800);

    // last, because the window stays on every page once it is open
    await db.CreateCommand($"""
        insert into mail_writing (owner_id, id, mode, account_id, to_text, subject, body)
        select '{Alex}', gen_random_uuid(), 'reply', '{Private}', to_text, subject, body from picture_writing
        """).ExecuteNonQueryAsync();
    app.Services.GetRequiredService<WritingOwners>().Add(Guid.Parse(Alex));
    await Shot("compose", camp, 1440, 900, then: "document.querySelector('.cw-bar').click()");
    await app.StopAsync();
    await app.DisposeAsync();
}

/// <summary>Every account of the made-up person opens the same stand-in; no account is "connected", so no sync runs and the seeded copy stays as it is.</summary>
sealed class PictureMailboxes(NpgsqlDataSource db, string photos) : IMailServerFactory
{
    public Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct) => Task.FromResult<IMailServer?>(new PictureMailbox(db, photos, accountId));
    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AccountRef>>([]);
}

/// <summary>What the reading page asks of a mailbox, answered from the made-up mail; everything else is not needed for a picture.</summary>
sealed class PictureMailbox(NpgsqlDataSource db, string photos, Guid account) : IMailServer
{
    public bool IsGmail => true;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct)
    {
        await using var command = db.CreateCommand("select gmail_id, arrived from mail_header where account_id = $1 and thread_id = $2");
        command.Parameters.AddWithValue(account);
        command.Parameters.AddWithValue(threadId);
        await using var r = await command.ExecuteReaderAsync(ct);
        var all = new List<ThreadMember>();
        while (await r.ReadAsync(ct)) all.Add(new ThreadMember(r.GetString(0), r.GetFieldValue<DateTimeOffset>(1)));
        return all;
    }

    public async Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            select h.folder_id, h.uid, h.gmail_id, h.thread_id, h.from_text, h.subject, h.arrived, h.seen, h.starred, p.body, p.html, p.files, p.to_text
            from mail_header h join picture_mail p using (gmail_id) where h.account_id = $1 and h.gmail_id = any($2)
            """);
        command.Parameters.AddWithValue(account);
        command.Parameters.AddWithValue(mails.Select(m => m.GmailId).ToArray());
        await using var r = await command.ExecuteReaderAsync(ct);
        var all = new List<ThreadMail>();
        while (await r.ReadAsync(ct))
        {
            var (body, html, names, at) = (r.GetString(9), r.GetBoolean(10), r.GetFieldValue<string[]>(11), r.GetFieldValue<DateTimeOffset>(6));
            var header = new MailHeader(r.GetString(0), (uint)r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), at, body, r.GetBoolean(7), r.GetBoolean(8), names.Length > 0, 4096, at);
            var pictures = html ? names.Select(n => new InlinePicture(Path.GetFileNameWithoutExtension(n), "image/jpeg", File.ReadAllBytes(Path.Combine(photos, n)))).ToList() : [];
            var files = names.Select((n, i) => new ThreadFile((i + 2).ToString(), n, html ? "image/jpeg" : "application/pdf", html ? pictures[i].Data.Length : 84_000, html)).ToList();
            var page = html ? "<div style=\"font-family:sans-serif;font-size:15px\"><p>" + body + "</p><div style=\"display:flex;gap:8px\">"
                + string.Concat(pictures.Select(p => $"<img src=\"cid:{p.ContentId}\" style=\"width:{(pictures.Count == 1 ? "100%;max-width:340px" : "32%")};border-radius:10px\">")) + "</div></div>" : null;
            all.Add(new ThreadMail(header, [r.GetString(12)], [], body, page, files, pictures, Arrived: at));
        }
        return all;
    }

    public Task SetFlagsAsync(string folderId, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) => Task.CompletedTask;

    static Exception No() => new MailServerException("mail.failed", "The stand-in mailbox of the pictures does not do this.");
    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => throw No();
    public Task<IReadOnlyList<MailHeader>> HeadersAsync(string folderId, uint sinceUid, int max, CancellationToken ct) => throw No();
    public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => throw No();
    public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string folderId, uint beforeUid, int max, CancellationToken ct) => throw No();
    public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string folderId, IReadOnlyList<string> gmailIds, CancellationToken ct) => throw No();
    public Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct) => throw No();
    public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) => throw No();
    public Task<FolderMarks> MarksAsync(string folderId, CancellationToken ct) => throw No();
    public Task<FolderHits> UnsubscribableAsync(string folderId, uint fromUid, uint toUid, CancellationToken ct) => throw No();
    public Task<MailFolder> CreateFolderAsync(string name, CancellationToken ct) => throw No();
    public Task<ListHeaders> ListHeadersAsync(string folderId, uint uid, CancellationToken ct) => throw No();
    public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => throw No();
    public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => throw No();
    public Task AddLabelsAsync(string folderId, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) => throw No();
    public Task<IReadOnlyList<MailHeader>> SearchAsync(string query, int max, CancellationToken ct, SearchDays? days = null) => throw No();
    public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => throw No();
    public Task<MailBody> BodyAsync(string folderId, uint uid, bool markSeen, CancellationToken ct) => throw No();
    public Task<Stream> AttachmentAsync(string folderId, uint uid, string partId, CancellationToken ct) => throw No();
    public Task MoveAsync(string folderId, IReadOnlyList<uint> uids, string targetFolderId, CancellationToken ct) => throw No();
    public Task DeleteAsync(string folderId, IReadOnlyList<uint> uids, CancellationToken ct) => throw No();
    public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) => throw No();
    public Task SendAsync(OutgoingMail mail, CancellationToken ct) => throw No();
    public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => throw No();
    public Task<bool> WasSentAsync(string messageId, CancellationToken ct) => throw No();
    public Task<MailFolder?> InboxAsync(CancellationToken ct) => throw No();
    public Task<bool> WaitForChangeAsync(string folderId, TimeSpan max, CancellationToken ct) => throw No();
}

/// <summary>One headless Chromium, driven over its debugging socket (no package).</summary>
sealed class Browser : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly string _profile = Directory.CreateTempSubdirectory("mail-pictures-").FullName;
    private Process _process = null!;
    private string _session = "";
    private int _id;

    public static async Task<Browser> StartAsync()
    {
        var program = new[] { "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome" }.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("no Chromium on this machine");
        var browser = new Browser();
        var start = new ProcessStartInfo(program) { RedirectStandardError = true };
        foreach (var a in new[] { "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--remote-debugging-port=0", "--user-data-dir=" + browser._profile, "about:blank" })
            start.ArgumentList.Add(a);
        browser._process = Process.Start(start)!;
        string? url = null;
        while (url is null && await browser._process.StandardError.ReadLineAsync() is { } line)
            if (line.IndexOf("ws://", StringComparison.Ordinal) is var at and >= 0) url = line[at..].Trim();
        _ = browser._process.StandardError.ReadToEndAsync();
        await browser._socket.ConnectAsync(new Uri(url!), default);
        var target = (await browser.SendAsync("Target.createTarget", new { url = "about:blank" })).GetProperty("targetId").GetString();
        browser._session = (await browser.SendAsync("Target.attachToTarget", new { targetId = target, flatten = true })).GetProperty("sessionId").GetString()!;
        await browser.SendAsync("Network.enable", new { });
        return browser;
    }

    public async Task SignInAsync(string url, string name, string token, string language)
    {
        await SendAsync("Network.clearBrowserCookies", new { });
        await SendAsync("Network.setCookie", new { url, name, value = token, httpOnly = true });
        await SendAsync("Network.setExtraHTTPHeaders", new { headers = new Dictionary<string, string> { ["Accept-Language"] = language } });
        await SendAsync("Emulation.setLocaleOverride", new { locale = language == "de" ? "de-DE" : "en-GB" });
        await SendAsync("Emulation.setTimezoneOverride", new { timezoneId = "Europe/Berlin" });
    }

    public async Task ShotAsync(string url, int width, int height, bool dark, string? then, string file)
    {
        var phone = width < 600;
        await SendAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 2, mobile = phone });
        await SendAsync("Emulation.setTouchEmulationEnabled", new { enabled = phone });
        await SendAsync("Emulation.setEmulatedMedia", new { features = new[] { new { name = "prefers-color-scheme", value = dark ? "dark" : "light" } } });
        await SendAsync("Page.navigate", new { url });
        await Task.Delay(2000);
        if (then is not null) { await AskAsync(then); await Task.Delay(1500); }
        var shot = await SendAsync("Page.captureScreenshot", new { format = "png" });
        await File.WriteAllBytesAsync(file, shot.GetProperty("data").GetBytesFromBase64());
        if (Environment.GetEnvironmentVariable("PICTURES_ASK") is { } ask) Console.WriteLine(await AskAsync(ask));
        // what a picture cannot show by itself: a page wider than its window
        var wide = await AskAsync("document.documentElement.scrollWidth > window.innerWidth");
        Console.WriteLine(Path.GetFileName(file) + (wide.ValueKind == JsonValueKind.True ? " (wider than its window)" : ""));
    }

    private async Task<JsonElement> AskAsync(string expression)
    {
        var answer = await SendAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true });
        return answer.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }

    private async Task<JsonElement> SendAsync(string method, object parameters)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var id = ++_id;
        var message = new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = parameters };
        if (_session.Length > 0) message["sessionId"] = _session;
        await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, limit.Token);
        var buffer = new byte[256 * 1024];
        using var whole = new MemoryStream();
        while (true)
        {
            var got = await _socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            whole.Write(buffer, 0, got.Count);
            if (!got.EndOfMessage) continue;
            using var doc = JsonDocument.Parse(whole.ToArray());
            whole.SetLength(0);
            if (!doc.RootElement.TryGetProperty("id", out var its) || its.GetInt32() != id) continue;          // an event
            if (doc.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException(method + ": " + error);
            return doc.RootElement.GetProperty("result").Clone();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Dispose();
        _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        _process.Dispose();
        try { Directory.Delete(_profile, recursive: true); }
        catch (IOException) { /* still being written */ }
    }
}
