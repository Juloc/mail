using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Accounts;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests;

/// <summary>Hands out the fake mailbox and writes down every call made on it, so a test can say what the tools did and did not do (no flag set, no attachment read, markSeen always false).</summary>
internal sealed class RecordingFactory(FakeMailServerFactory inner) : IMailServerFactory
{
    public List<string> Calls { get; } = [];

    /// <summary>How many times the mailbox was opened (a tool that answers from the cache opens none).</summary>
    public int Opens { get; private set; }

    /// <summary>When set, opening the mailbox waits until its token fires: a Gmail that does not answer.</summary>
    public bool Hang { get; set; }

    public async Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        Opens++;
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        return await inner.OpenAsync(ownerId, accountId, ct) is { } server ? new Recording(server, Calls) : null;
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => inner.ConnectedAccountsAsync(ct);

    private sealed class Recording(IMailServer s, List<string> calls) : IMailServer
    {
        public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) { calls.Add("Folders"); return s.FoldersAsync(ct); }
        public Task<MailFolder?> InboxAsync(CancellationToken ct) { calls.Add("Inbox"); return s.InboxAsync(ct); }
        public Task<bool> WaitForChangeAsync(string f, TimeSpan max, CancellationToken ct) { calls.Add($"Wait:{f}"); return s.WaitForChangeAsync(f, max, ct); }
        public Task<IReadOnlyList<MailHeader>> HeadersAsync(string f, uint since, int max, CancellationToken ct) { calls.Add($"Headers:{f}:{since}"); return s.HeadersAsync(f, since, max, ct); }
        public Task<IReadOnlyDictionary<uint, DateTimeOffset>> ArrivalsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) { calls.Add($"Arrivals:{f}"); return s.ArrivalsAsync(f, uids, ct); }
        public Task<IReadOnlyList<MailHeader>> HeadersBeforeAsync(string f, uint before, int max, CancellationToken ct) { calls.Add($"HeadersBefore:{f}:{before}"); return s.HeadersBeforeAsync(f, before, max, ct); }
        public Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> FindAsync(string f, IReadOnlyList<string> ids, CancellationToken ct) { calls.Add($"Find:{f}"); return s.FindAsync(f, ids, ct); }
        public Task<IReadOnlyDictionary<string, string>> RolesAsync(CancellationToken ct) { calls.Add("Roles"); return s.RolesAsync(ct); }
        public Task<FolderMarks> MarksAsync(string f, CancellationToken ct) { calls.Add($"Marks:{f}"); return s.MarksAsync(f, ct); }
        public Task<FolderHits> UnsubscribableAsync(string f, uint from, uint to, CancellationToken ct) { calls.Add($"Unsubscribable:{f}"); return s.UnsubscribableAsync(f, from, to, ct); }
        public Task<MailFolder> CreateFolderAsync(string n, CancellationToken ct) { calls.Add($"CreateFolder:{n}"); return s.CreateFolderAsync(n, ct); }
        public Task<ListHeaders> ListHeadersAsync(string f, uint uid, CancellationToken ct) { calls.Add($"ListHeaders:{f}"); return s.ListHeadersAsync(f, uid, ct); }
        public Task<IReadOnlyList<MailHeader>> HeadersOfAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) { calls.Add($"HeadersOf:{f}"); return s.HeadersOfAsync(f, uids, ct); }
        public Task<IReadOnlyDictionary<uint, IReadOnlyList<string>>> LabelsAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) { calls.Add($"Labels:{f}"); return s.LabelsAsync(f, uids, ct); }
        public Task AddLabelsAsync(string f, IReadOnlyList<uint> uids, IReadOnlyList<string> labels, CancellationToken ct) { calls.Add($"AddLabels:{f}"); return s.AddLabelsAsync(f, uids, labels, ct); }
        public Task<IReadOnlyList<MailHeader>> SearchAsync(string q, int max, CancellationToken ct, SearchDays? days = null) { calls.Add($"Search:{q}"); return s.SearchAsync(q, max, ct, days); }
        public Task<IReadOnlyList<SearchHit>> SearchHitsAsync(string query, int max, SearchFilter filter, CancellationToken ct) => SearchHits.Of(SearchAsync(query, max, ct, filter.Days));
        public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) { calls.Add("ReadThread"); return s.ReadThreadAsync(mails, ct); }
        public Task<MailFile?> FileAsync(ThreadRef mail, string part, CancellationToken ct) { calls.Add($"File:{part}"); return s.FileAsync(mail, part, ct); }
        public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) { calls.Add("ThreadMembers"); return s.ThreadMembersAsync(threadId, ct); }
        public Task<MailBody> BodyAsync(string f, uint uid, bool markSeen, CancellationToken ct) { calls.Add($"Body:{f}:{uid}:markSeen={markSeen}"); return s.BodyAsync(f, uid, markSeen, ct); }
        public Task<Stream> AttachmentAsync(string f, uint uid, string part, CancellationToken ct) { calls.Add($"Attachment:{f}:{uid}:{part}"); return s.AttachmentAsync(f, uid, part, ct); }
        public Task MoveAsync(string f, IReadOnlyList<uint> uids, string target, CancellationToken ct) { calls.Add($"Move:{f}:{string.Join(',', uids)}:{target}"); return s.MoveAsync(f, uids, target, ct); }
        public Task SetFlagsAsync(string f, IReadOnlyList<uint> uids, bool? seen, bool? starred, CancellationToken ct) { calls.Add($"SetFlags:{f}"); return s.SetFlagsAsync(f, uids, seen, starred, ct); }
        public Task<uint> SaveDraftAsync(OutgoingMail mail, CancellationToken ct) { calls.Add("SaveDraft"); return s.SaveDraftAsync(mail, ct); }
        public Task DeleteAsync(string f, IReadOnlyList<uint> uids, CancellationToken ct) { calls.Add($"Delete:{f}:{string.Join(',', uids)}"); return s.DeleteAsync(f, uids, ct); }
        public Task SendAsync(OutgoingMail mail, CancellationToken ct) { calls.Add("Send"); return s.SendAsync(mail, ct); }
        public Task<bool> WasSentAsync(string messageId, CancellationToken ct) { calls.Add("WasSent"); return s.WasSentAsync(messageId, ct); }
        public bool IsGmail => s.IsGmail;
        public Task KeepSentAsync(OutgoingMail mail, CancellationToken ct) => s.KeepSentAsync(mail, ct);
        public ValueTask DisposeAsync() => s.DisposeAsync();
    }
}

/// <summary>One person of a test: the id, the session (for a direct call of a service as a page would make it) and an access token (for the tool door).</summary>
internal sealed record Person(Guid Id, string Session, string Bearer, Guid Account = default);

/// <summary>The app on a test database with the fake mailbox behind <see cref="IMailServerFactory"/>, people with a session and a token, and the two ways to call a tool: the tool door and the service itself.</summary>
internal sealed class ToolHarness : IAsyncDisposable
{
    private ToolHarness(AppKit kit, FakeMailServer server, FakeMailServerFactory fake, RecordingFactory factory)
    {
        Kit = kit;
        Server = server;
        Fake = fake;
        Factory = factory;
    }

    public AppKit Kit { get; }
    public FakeMailServer Server { get; }
    public FakeMailServerFactory Fake { get; }
    public RecordingFactory Factory { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DataSources Data => Kit.App.Services.GetRequiredService<DataSources>();

    /// <param name="deleteForever">The switch for deleting for good; null leaves the app's own (off).</param>
    public static async Task<ToolHarness> StartAsync(Action<Microsoft.AspNetCore.Builder.WebApplicationBuilder>? more = null, bool background = true, bool? deleteForever = true)
    {
        var server = new FakeMailServer();
        var fake = new FakeMailServerFactory(server);
        var factory = new RecordingFactory(fake);
        var kit = await AppKit.StartAsync(background, configure: b =>
        {
            b.Services.AddSingleton<IMailServerFactory>(factory);
            if (deleteForever is { } on) b.Services.AddSingleton(new Mail.Organize.OrganizeSwitches(on));
            more?.Invoke(b);
        });
        return new ToolHarness(kit, server, fake, factory);
    }

    /// <summary>A person with the role (member: read and write; viewer: read), a mailbox connected unless told not to, a session and an access token.</summary>
    public async Task<Person> AddAsync(string name, string role = "member", bool connected = true, string cleanup = Cleanup.Review)
    {
        var (id, session) = await Kit.AddPersonAsync(name, role);
        var account = connected ? await Kit.AddAccountAsync(id, name.ToLowerInvariant().Replace(' ', '.') + "@example.com", "Privat", cleanup) : null;
        if (account is not null) Fake.Connect(id, account.Id);
        await using var tx = await SqlTx.BeginAsync(Data.Write, Ct);
        var made = (await new AccessTokenStore(Data.Write).CreateAsync(tx, id, id, "test token", 30, false, DateTimeOffset.UtcNow, Ct))!;
        await tx.CommitAsync(Ct);
        return new Person(id, session, made.Token, account?.Id ?? default);
    }

    /// <summary>The folders the sync cache knows for an account (what propose_move checks a target against): the ones the tests move between, and a label the fake server does not have.</summary>
    public async Task SeedFoldersAsync(Guid owner, Guid account, params string[] folders)
    {
        foreach (var f in folders.Length == 0 ? ["INBOX", "Familie", "[Gmail]/Trash", "Old label"] : folders)
            await Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, $3, $3, 'label') on conflict do nothing", Ct, owner, account, f);
    }

    /// <summary>Sets the cleanup level of an account (the person changing it in the settings).</summary>
    public async Task SetCleanupAsync(Guid owner, Guid account, string level) =>
        await Data.Write.ExecAsync("update mail_account set cleanup = $3 where owner_id = $1 and id = $2", Ct, owner, account, level);

    /// <summary>A further account of the person with a mailbox of its own (a second fake), so two accounts can hold different mail.</summary>
    public async Task<(Guid Account, FakeMailServer Server)> AddAccountAsync(Person person, string address, string name = "Arbeit")
    {
        var account = await Kit.AddAccountAsync(person.Id, address, name, Cleanup.Review);
        var server = new FakeMailServer();
        Fake.Connect(person.Id, account.Id, server);
        return (account.Id, server);
    }

    public T Svc<T>() where T : class => Kit.App.Services.GetRequiredService<T>();

    /// <summary>What the outbox worker does a minute later: sends what an approved proposal queued.</summary>
    public Task<int> SendDueAsync() =>
        new Mail.Outbox.OutboxWorker(Data, Kit.App.Services, Svc<Mail.Outbox.OutboxNotice>(), new Mail.Tests.Compose.TestClock(DateTimeOffset.UtcNow.AddMinutes(1)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Mail.Outbox.OutboxWorker>.Instance).RunOnceAsync(Ct);

    /// <summary>Runs a service as the person, the way a page runs it (their session, their permission, one transaction for a write). No gate of the tool door stands in front: this is what the door runs once a call is approved.</summary>
    public async Task<Base.Core.Result<TOut>> RunAsync<TIn, TOut>(Person person, Service<TIn, TOut> service, TIn input)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(person.Session, Ct);
        return await request.Run(service, input, Ct);
    }

    /// <summary>One call of a tool through <c>POST /api/mcp/v1</c> with the person's access token: whether it failed and the answer (the text of the first content, as JSON).</summary>
    public Task<(bool IsError, JsonNode Body)> CallAsync(Person person, string tool, object? arguments = null) => CallAsync(Kit, person.Bearer, tool, arguments);

    public static async Task<(bool IsError, JsonNode Body)> CallAsync(AppKit kit, string bearer, string tool, object? arguments = null)
    {
        var rpc = JsonSerializer.Serialize(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new { name = tool, arguments = arguments ?? new { } } });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mcp/v1") { Content = new StringContent(rpc, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        var response = await kit.Client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        var result = JsonNode.Parse(text)!["result"]!;
        return (result["isError"]!.GetValue<bool>(), JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!);
    }

    /// <summary>A member of an object whatever its case (the door writes the names its own way).</summary>
    public static JsonNode? P(JsonNode? node, string name) =>
        node is JsonObject o ? o.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;

    public async Task<string> StateAsync(Guid proposal) =>
        (await Data.Write.QueryAsync("select state from mail_proposal where id = $1", r => r.GetString(0), Ct, proposal)).Single();

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}
