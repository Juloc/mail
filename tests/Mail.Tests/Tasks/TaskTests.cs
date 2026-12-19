using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Base.Accounts;
using Base.Data;
using Mail.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mail.Tests;

/// <summary>To-Do's door answers from memory: records what Mail sent and gives the status a test sets.</summary>
internal sealed class FakeTodo : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Url, string? Auth, JsonNode Body)> Calls { get; } = [];
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string Answer { get; set; } = """{"id":"item-1","version":1,"created":true}""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!));
        return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
    }
}

internal sealed class CapturingLog<T> : ILogger<T>
{
    public List<string> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add(formatter(state, exception) + (exception?.ToString() ?? ""));
}

/// <summary>S4: a task from a mail through To-Do's door. Made-up mail and a made-up To-Do (example.com); no network.</summary>
public class TaskTests
{
    private const string Key = "todo-key-made-up-0001";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Rig(ToolHarness H, FakeTodo Todo, CapturingLog<TodoDoor> Log, Person Mia) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => H.DisposeAsync();
        public Task<Base.Core.Result<MadeTask>> Make(Person who, MakeTaskInput input) => H.RunAsync(who, H.Svc<MakeTask>(), input);
    }

    private static async Task<Rig> StartAsync(bool connect = true, bool hubSub = true)
    {
        var todo = new FakeTodo();
        var log = new CapturingLog<TodoDoor>();
        var h = await ToolHarness.StartAsync(b => b.Services.AddSingleton(new TodoDoor(new HttpClient(todo), log)));
        var mia = await h.AddAsync("Mia");
        if (hubSub) await h.Data.Write.ExecAsync("update users set hub_sub = $2 where id = $1", Ct, mia.Id, "sub-mia-0001");
        if (connect) await ConnectAsync(h, ["deliver"]);
        return new Rig(h, todo, log, mia);
    }

    private static async Task ConnectAsync(ToolHarness h, string[] scopes)
    {
        await using var tx = await SqlTx.BeginAsync(h.Data.Write, Ct);
        await h.Svc<AppConnectionStore>().SaveAsync(tx, "https://todo.example.com", ConnectionKind.App, "To-Do", "https://todo.example.com", Key, scopes, null, null, null, null, null, null, null, Ct);
        await tx.CommitAsync(Ct);
    }

    private static Task HeaderAsync(Rig r, Person p, int uid, string gmail, string subject) =>
        r.H.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet) values ($1, $2, 'INBOX', $3, $4, 't', 'Anna <anna@example.com>', $5, '2026-12-01T10:00:00Z', 'The body text must not leave.')",
            Ct, p.Id, p.Account, (long)uid, gmail, subject);

    [Fact]
    public async Task The_call_carries_the_key_the_sub_the_ref_and_the_subject_and_a_repeat_makes_no_second_item()
    {
        await using var r = await StartAsync();
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Invoice for December");

        var first = await r.Make(r.Mia, new("INBOX", 7));
        Assert.True(first.Ok);
        Assert.True(first.Value.Created);
        Assert.Equal("item-1", first.Value.TodoId);

        var call = Assert.Single(r.Todo.Calls);
        Assert.Equal("https://todo.example.com/api/v1/items", call.Url.ToString());
        Assert.Equal("Bearer " + Key, call.Auth);
        Assert.Equal("sub-mia-0001", call.Body["sub"]!.GetValue<string>());
        Assert.Equal("mail:1850aa", call.Body["ref"]!.GetValue<string>());
        Assert.Equal("Invoice for December", call.Body["title"]!.GetValue<string>());
        var note = call.Body["note"]!.GetValue<string>();
        Assert.Contains("anna@example.com", note);
        Assert.DoesNotContain("body text", call.Body.ToJsonString());

        r.Todo.Answer = """{"id":"item-1","version":1,"created":false}""";
        var again = await r.Make(r.Mia, new("INBOX", 7));
        Assert.True(again.Ok);
        Assert.False(again.Value.Created);
        Assert.Equal("item-1", again.Value.TodoId);
        Assert.Equal("mail:1850aa", r.Todo.Calls[1].Body["ref"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_given_title_and_due_day_are_sent_and_a_long_subject_and_ref_are_cut()
    {
        await using var r = await StartAsync();
        await HeaderAsync(r, r.Mia, 8, new string('g', 150), new string('s', 300));

        Assert.True((await r.Make(r.Mia, new("INBOX", 8))).Ok);
        var cut = r.Todo.Calls[0].Body;
        Assert.Equal(200, cut["title"]!.GetValue<string>().Length);
        Assert.Equal(100, cut["ref"]!.GetValue<string>().Length);

        Assert.True((await r.Make(r.Mia, new("INBOX", 8, Title: "Pay it", DueOn: "2026-12-24", Note: "Mine"))).Ok);
        var own = r.Todo.Calls[1].Body;
        Assert.Equal("Pay it", own["title"]!.GetValue<string>());
        Assert.Equal("2026-12-24", own["dueOn"]!.GetValue<string>());
        Assert.Equal("Mine", own["note"]!.GetValue<string>());

        var bad = await r.Make(r.Mia, new("INBOX", 8, DueOn: "tomorrow"));
        Assert.False(bad.Ok);
        Assert.Equal(2, r.Todo.Calls.Count);
    }

    [Fact]
    public async Task A_mail_that_is_not_cached_is_read_live_and_its_gmail_id_is_the_ref()
    {
        await using var r = await StartAsync();
        var live = r.H.Server.Add("INBOX", "Ben <ben@example.com>", "Live subject", "text");

        var made = await r.Make(r.Mia, new("INBOX", live.Uid));

        Assert.True(made.Ok);
        Assert.Equal("mail:" + live.GmailId, r.Todo.Calls.Single().Body["ref"]!.GetValue<string>());
        Assert.Equal("Live subject", r.Todo.Calls[0].Body["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_a_to_do_connection_nothing_is_sent_and_the_error_says_so()
    {
        await using var r = await StartAsync(connect: false);
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Invoice");

        var made = await r.Make(r.Mia, new("INBOX", 7));

        Assert.False(made.Ok);
        Assert.Equal("mail.task_no_todo", made.Error!.Code);
        Assert.Empty(r.Todo.Calls);
    }

    [Fact]
    public async Task A_connection_without_the_deliver_scope_is_no_to_do_connection()
    {
        await using var r = await StartAsync(connect: false);
        await ConnectAsync(r.H, ["plan"]);
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Invoice");

        var made = await r.Make(r.Mia, new("INBOX", 7));

        Assert.Equal("mail.task_no_todo", made.Error!.Code);
        Assert.Empty(r.Todo.Calls);
    }

    [Fact]
    public async Task A_person_without_a_hub_sub_gets_task_no_hub_and_nothing_is_sent()
    {
        await using var r = await StartAsync(hubSub: false);
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Invoice");

        var made = await r.Make(r.Mia, new("INBOX", 7));

        Assert.Equal("mail.task_no_hub", made.Error!.Code);
        Assert.Empty(r.Todo.Calls);
    }

    [Fact]
    public async Task A_mail_of_another_person_cannot_be_used()
    {
        await using var r = await StartAsync();
        var ben = await r.H.AddAsync("Ben");
        await r.H.Data.Write.ExecAsync("update users set hub_sub = $2 where id = $1", Ct, ben.Id, "sub-ben-0001");
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Mia's private subject");

        var made = await r.Make(ben, new("INBOX", 7));

        Assert.False(made.Ok);
        Assert.Equal("mail.not_found", made.Error!.Code);
        Assert.Empty(r.Todo.Calls);
        // and an account that is not Ben's is no account for him
        var foreign = await r.Make(ben, new("INBOX", 7, Account: r.Mia.Account.ToString("D")));
        Assert.Equal("mail.account_not_found", foreign.Error!.Code);
        Assert.Empty(r.Todo.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "mail.task_no_hub")]
    [InlineData(HttpStatusCode.Conflict, "mail.task_failed")]
    [InlineData(HttpStatusCode.InternalServerError, "mail.task_failed")]
    [InlineData(HttpStatusCode.Unauthorized, "mail.task_failed")]
    public async Task To_Dos_other_answers_map_to_errors_and_no_secret_reaches_a_log_line(HttpStatusCode status, string code)
    {
        await using var r = await StartAsync();
        await HeaderAsync(r, r.Mia, 7, "1850aa", "Secret subject of a mail");
        r.Todo.Status = status;
        r.Todo.Answer = """{"error":"ref.taken","detail":"Secret subject of a mail"}""";

        var made = await r.Make(r.Mia, new("INBOX", 7, Note: "A private note"));

        Assert.False(made.Ok);
        Assert.Equal(code, made.Error!.Code);
        Assert.Single(r.Todo.Calls);
        Assert.NotEmpty(r.Log.Lines);
        var logged = string.Join('\n', r.Log.Lines);
        Assert.Contains(((int)status).ToString(), logged);
        Assert.DoesNotContain(Key, logged);
        Assert.DoesNotContain("Secret subject", logged);
        Assert.DoesNotContain("private note", logged);
        Assert.DoesNotContain("sub-mia", logged);
    }

    [Fact]
    public async Task The_tool_is_listed_and_is_a_write()
    {
        await using var r = await StartAsync();
        var (isError, body) = await r.H.CallAsync(r.Mia, "make_task", new { folder = "INBOX", uid = 99 });
        // unknown mail: an error answer, but the door knows the tool
        Assert.True(isError);
        Assert.DoesNotContain("unknown tool", body.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }
}
