using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Sync;
using Mail.Tests.Fakes;
using Mail.Tests.Inbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Tests.Reading;

/// <summary>A person with one connected account and a mailbox of their own, the app on a test database, and made-up mail only (SEC-06).</summary>
internal sealed record Reader(Guid Id, string Token, Guid Account, FakeMailServer Server);

internal sealed class ReadingKit : IAsyncDisposable
{
    public required AppKit Kit { get; init; }
    public required PerPersonMailboxes Boxes { get; init; }
    public required FakePictures Pictures { get; init; }          // another fetcher was given: this one is not asked

    /// <param name="deleteForever">Switches deleting for good on; else the app's own switch (off).</param>
    public static async Task<ReadingKit> StartAsync(ReadLimits? limits = null, bool deleteForever = false, Base.Web.Net.IOutsidePictures? pictures = null, bool listen = false, ILoggerProvider? logs = null)
    {
        var boxes = new PerPersonMailboxes();
        var fake = new FakePictures();          // no test ever asks a real server
        var kit = await AppKit.StartAsync(background: false, listen: listen, services: s =>
        {
            s.AddSingleton<IMailServerFactory>(boxes);
            s.AddSingleton(pictures ?? fake);
            if (logs is not null) s.AddSingleton(logs);
            if (limits is not null) s.AddSingleton(limits);
            if (deleteForever) s.AddSingleton(new Mail.Organize.OrganizeSwitches(true));
        });
        return new ReadingKit { Kit = kit, Boxes = boxes, Pictures = fake };
    }

    public async Task<Reader> PersonAsync(string name, string role = "member", string address = "me@example.com")
    {
        var (id, token) = await Kit.AddPersonAsync(name, role);
        var account = await Kit.AddAccountAsync(id, address);
        return new Reader(id, token, account.Id, Boxes.Connect(id, account.Id));
    }

    /// <summary>One sync round, so Mail's copy knows what the mailbox holds now.</summary>
    public async Task SyncAsync(Reader who)
    {
        await using var server = (await Boxes.OpenAsync(who.Id, who.Account, default))!;
        await Kit.App.Services.GetRequiredService<SyncRound>().RunAsync(who.Id, who.Account, server, default);
    }

    /// <summary>A page as the browser asks it, with what Mail still does after answering (marking as read) done.</summary>
    public async Task<HttpResponseMessage> GetAsync(Reader who, string url)
    {
        var response = await Kit.Client.SendAsync(Kit.Get(url, who.Token));
        await Kit.App.Services.GetRequiredService<ReadMarks>().DrainedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return response;
    }

    /// <summary>The page's HTML, its entities read back (the status must be 200).</summary>
    public async Task<string> PageAsync(Reader who, string url)
    {
        var response = await GetAsync(who, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    /// <summary>What the browser does with a button of a page: takes the form token from a page, then posts the fields; a redirect is not followed.</summary>
    public async Task<HttpResponseMessage> PostAsync(Reader who, string url, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var page = await (await GetAsync(who, "/")).Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(page, "name=\"_token\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields.Append(new("_token", token))) };
        post.Headers.Add("Cookie", Kit.Get("/", who.Token).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await Kit.Client.SendAsync(post);
    }

    public static string Address(Reader who, string id) => "/mail/" + who.Account.ToString("D") + "/" + id;

    public async Task<List<(string Id, bool Seen)>> CacheAsync(Reader who) =>
        await Kit.App.Services.GetRequiredService<NpgsqlDataSource>().QueryAsync("select gmail_id, seen from mail_header where owner_id = $1 order by gmail_id",
            r => (r.GetString(0), r.GetBoolean(1)), default, who.Id);

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Reader who, Func<IServiceProvider, Service<TIn, TOut>> service, TIn input)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(who.Token, CancellationToken.None);
        return await request.Run(service(scope.ServiceProvider), input, CancellationToken.None);
    }

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}

/// <summary>The lines the app logs, as they would be written.</summary>
internal sealed class LogLines : ILoggerProvider, ILogger
{
    public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)> All { get; } = [];

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => All.Enqueue((logLevel, formatter(state, exception)));

    public void Dispose() { }
}

internal static class ThreadMails
{
    /// <summary>Adds a mail that belongs to the conversation <paramref name="thread"/>.</summary>
    public static MailHeader InThread(this FakeMailServer server, string thread, string folder, string from, string subject, string text, bool seen = false, DateTimeOffset? date = null)
    {
        var added = server.Add(folder, from, subject, text, seen: seen, date: date);
        var header = added with { ThreadId = thread };
        server.Mails[server.Mails.IndexOf(added)] = header;
        server.Bodies[(folder, header.Uid)] = server.Bodies[(folder, header.Uid)] with { Header = header };
        return header;
    }

    public static void Body(this FakeMailServer server, MailHeader mail, string? text, string? html, IReadOnlyList<string>? to = null, IReadOnlyList<string>? cc = null, IReadOnlyList<string>? replyTo = null) =>
        server.Bodies[(mail.FolderId, mail.Uid)] = server.Bodies[(mail.FolderId, mail.Uid)] with { Text = text, Html = html, To = to ?? ["me@example.com"], Cc = cc ?? [], ReplyTo = replyTo };
}
