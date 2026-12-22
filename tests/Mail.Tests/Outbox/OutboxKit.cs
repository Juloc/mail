using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Outbox;
using Mail.Tests.Compose;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mail.Tests.Outbox;

/// <summary>Keeps every line a logger is given, with the exception if one was passed, so a test can say what never stands in the log.</summary>
internal sealed class Lines<T> : ILogger<T>
{
    public List<string> All { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { lock (All) All.Add(formatter(state, exception) + (exception is null ? "" : " " + exception)); }
}

internal sealed record RowState(string State, string? Reason, int Attempts, int Unsure, DateTimeOffset Due, string MessageId);

/// <summary>A person with a connected mailbox (the fake), a clock set by hand and a worker that runs only when the test says.</summary>
internal sealed partial class OutboxKit : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AppKit Kit { get; private set; } = null!;
    public FakeMailServer Server { get; } = new();
    public FakeMailServerFactory Factory { get; private set; } = null!;
    public TestClock Clock { get; } = new(new DateTimeOffset(DateTimeOffset.UtcNow.Year, DateTimeOffset.UtcNow.Month, DateTimeOffset.UtcNow.Day, 12, 0, 0, TimeSpan.Zero));
    public Lines<OutboxWorker> Log { get; } = new();
    public Guid Person { get; private set; }
    public string Session { get; private set; } = "";
    public Guid Account { get; private set; }
    public OutboxWorker Worker { get; private set; } = null!;

    public static async Task<OutboxKit> StartAsync(string name = "anna")
    {
        var kit = new OutboxKit();
        kit.Factory = new FakeMailServerFactory(kit.Server);
        kit.Kit = await AppKit.StartAsync(background: false, configure: b => b.Services.AddSingleton<IMailServerFactory>(kit.Factory));
        (kit.Person, kit.Session) = await kit.Kit.AddPersonAsync(name, "member");
        kit.Account = (await kit.Kit.AddAccountAsync(kit.Person)).Id;
        kit.Factory.Connect(kit.Person, kit.Account);
        kit.Restart();
        return kit;
    }

    public T Svc<T>() where T : notnull => Kit.App.Services.GetRequiredService<T>();
    public DataSources Data => Svc<DataSources>();

    /// <summary>A new worker, as after a start of the app.</summary>
    public OutboxWorker NewWorker() => new(Data, new ServiceCollection().AddSingleton<IMailServerFactory>(Factory).BuildServiceProvider(), Svc<OutboxNotice>(), Clock, Log);

    public void Restart() => Worker = NewWorker();

    public void Advance(TimeSpan by) => Clock.Now += by;

    public Task<int> RoundAsync() => Worker.RunOnceAsync(Ct);

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Service<TIn, TOut> service, TIn input, string? session = null)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(session ?? Session, Ct);
        return await request.Run(service, input, Ct);
    }

    public static ComposeInput Letter(string subject = "Hallo", string text = "Ein Gruss", string to = "bert@example.com", params OutgoingFile[] files) => new([to], [], [], subject, text, null, files);

    /// <summary>"Senden", and the ten seconds pass.</summary>
    public async Task<Guid> QueueAsync(ComposeInput? input = null)
    {
        var queued = await RunAsync(new QueueSend(Clock, Kit.App.Services), input ?? Letter());
        Assert.True(queued.Ok);
        Advance(TimeSpan.FromSeconds(11));
        return queued.Value;
    }

    public async Task<RowState?> RowAsync(Guid id) => (await Data.Write.QueryAsync("select state, reason, attempts, unsure, due_at, message_id from mail_outbox where id = $1",
        static r => new RowState(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt32(2), r.GetInt16(3), r.GetFieldValue<DateTimeOffset>(4), r.GetString(5)), Ct, id)).FirstOrDefault();

    public Task<long> RowsAsync() => Data.Write.ScalarAsync<long>("select count(*) from mail_outbox", Ct);

    public async Task<IReadOnlyList<(string Title, string Body, string? Link)>> NoticesAsync() => await Data.Write.QueryAsync("select title, body, link from notifications where user_id = $1 order by id",
        static r => (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)), Ct, Person);

    // ---- the pages ----

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    public async Task<(HttpStatusCode Status, string Html)> GetAsync(string url, string? session = null)
    {
        var response = await Kit.Client.SendAsync(Kit.Get(url, session ?? Session), Ct);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)));
    }

    /// <summary>What the browser does: the token from a page of the person, then the post of the form.</summary>
    public async Task<HttpResponseMessage> PostAsync(string url, IEnumerable<KeyValuePair<string, string>> fields, string? session = null)
    {
        var (_, page) = await GetAsync("/compose", session);
        List<KeyValuePair<string, string>> all = [.. fields, new("_token", TokenPattern().Match(page).Groups[1].Value)];
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(all) };
        post.Headers.Add("Cookie", Kit.Get(url, session ?? Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await Kit.Client.SendAsync(post, Ct);
    }

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}
