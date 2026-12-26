using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mail.Tests.Browser;

/// <summary>One headless Chromium of this machine, driven over its own debugging socket (no package): open a page with a session cookie at a window size and ask it a question. Null when there is no Chromium.</summary>
internal sealed partial class Chromium : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly string _profile = Path.Combine(Path.GetTempPath(), "mail-browser-" + Guid.NewGuid().ToString("N"));
    private Process _process = null!;
    private string _session = "";
    private int _id;

    [GeneratedRegex(@"ws://\S+")]
    private static partial Regex Address();

    public static string? Program() =>
        new[] { "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable" }.FirstOrDefault(File.Exists);

    public static async Task<Chromium?> StartAsync(CancellationToken ct)
    {
        if (Program() is not { } program) return null;
        var browser = new Chromium();
        var start = new ProcessStartInfo(program) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "--headless=new", "--no-sandbox", "--disable-gpu", "--disable-extensions", "--disable-component-update", "--hide-scrollbars", "--remote-debugging-port=0", "--user-data-dir=" + browser._profile, "about:blank" })
            start.ArgumentList.Add(a);
        browser._process = Process.Start(start)!;
        string? url = null;
        while (url is null && await browser._process.StandardError.ReadLineAsync(ct) is { } line)
            if (Address().Match(line) is { Success: true } found) url = found.Value;
        Assert.NotNull(url);
        _ = browser._process.StandardError.ReadToEndAsync(CancellationToken.None);          // the pipe must not fill up
        _ = browser._process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        await browser._socket.ConnectAsync(new Uri(url!), ct);
        var target = (await browser.SendAsync("Target.createTarget", new { url = "about:blank" }, ct)).GetProperty("targetId").GetString();
        browser._session = (await browser.SendAsync("Target.attachToTarget", new { targetId = target, flatten = true }, ct)).GetProperty("sessionId").GetString()!;
        return browser;
    }

    public async Task SignInAsync(string url, string name, string token, CancellationToken ct) => await SendAsync("Network.setCookie", new { url, name, value = token }, ct);

    public async Task OpenAsync(string url, int width, int height, CancellationToken ct)
    {
        await SendAsync("Emulation.setDeviceMetricsOverride", new { width, height, deviceScaleFactor = 1, mobile = false }, ct);
        await SendAsync("Page.navigate", new { url }, ct);
        var wanted = JsonSerializer.Serialize(url);
        for (var i = 0; i < 200; i++)
        {
            if (await AskAsync($"location.href.split('#')[0] === {wanted} && document.readyState === 'complete'", ct) is { ValueKind: JsonValueKind.True }) break;
            await Task.Delay(50, ct);
        }
        await AskAsync("document.fonts.ready.then(() => new Promise((r) => setTimeout(r, 300)))", ct);
    }

    /// <summary>The value of a script's expression.</summary>
    public async Task<JsonElement> AskAsync(string expression, CancellationToken ct)
    {
        var answer = await SendAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true }, ct);
        return answer.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }

    private async Task<JsonElement> SendAsync(string method, object parameters, CancellationToken ct)
    {
        var id = ++_id;
        var message = new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = parameters };
        if (_session.Length > 0) message["sessionId"] = _session;
        await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);
        var buffer = new byte[64 * 1024];
        using var whole = new MemoryStream();
        while (true)
        {
            var got = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
            whole.Write(buffer, 0, got.Count);
            if (!got.EndOfMessage) continue;
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(whole.ToArray()));
            whole.SetLength(0);
            if (!doc.RootElement.TryGetProperty("id", out var its) || its.GetInt32() != id) continue;          // an event
            Assert.False(doc.RootElement.TryGetProperty("error", out var error), method + ": " + error);
            return doc.RootElement.GetProperty("result").Clone();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Dispose();
        try { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
        catch (InvalidOperationException) { /* it is gone already */ }
        _process.Dispose();
        try { Directory.Delete(_profile, recursive: true); }
        catch (IOException) { /* still being written: the system's temporary folder keeps it */ }
    }
}
