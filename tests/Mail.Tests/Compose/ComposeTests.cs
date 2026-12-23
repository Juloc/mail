using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Outbox;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Tests.Compose;

/// <summary>A clock a test sets by hand, so the ten seconds of the Undo need no waiting.</summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Slice F: the outbox with its ten seconds, the Undo, the checks of a mail, the reply and the draft. The mailbox is the in-memory fake.</summary>
public sealed class ComposeTests
{
    private static ComposeInput Msg(string to = "anna@example.com", string subject = "Hallo", string text = "Ein Gruss") => new([to], [], [], subject, text, null, []);

    private static async Task<Result<T>> RunAs<TIn, T>(AppKit kit, string token, Service<TIn, T> service, TIn input)
    {
        await using var scope = kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(token, CancellationToken.None);
        return await request.Run(service, input, CancellationToken.None);
    }

    private static Task<long> Rows(AppKit kit, Guid owner) =>
        kit.App.Services.GetRequiredService<DataSources>().Write.ScalarAsync<long>("select count(*) from mail_outbox where owner_id = $1", CancellationToken.None, owner);

    private static OutboxWorker Worker(AppKit kit, FakeMailServerFactory factory, TimeProvider clock) =>
        new(kit.App.Services.GetRequiredService<DataSources>(), new ServiceCollection().AddSingleton<IMailServerFactory>(factory).BuildServiceProvider(), kit.App.Services.GetRequiredService<OutboxNotice>(), clock, NullLogger<OutboxWorker>.Instance);

    [Fact]
    public async Task Undo_within_ten_seconds_sends_nothing()
    {
        await using var kit = await AppKit.StartAsync(background: false);
        var (id, token) = await kit.AddPersonAsync("anna-undo", "member");
        var account = await kit.AddAccountAsync(id);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var queued = await RunAs(kit, token, new QueueSend(clock, kit.App.Services), Msg());
        Assert.True(queued.Ok);
        clock.Now = clock.Now.AddSeconds(9);
        Assert.True((await RunAs(kit, token, new UndoSend(clock), queued.Value)).Ok);
        var fake = new FakeMailServer();
        var factory = new FakeMailServerFactory(fake);
        factory.Connect(id, account.Id);
        clock.Now = clock.Now.AddSeconds(30);
        Assert.Equal(0, await Worker(kit, factory, clock).RunOnceAsync(CancellationToken.None));
        Assert.Empty(fake.Sent);
        Assert.Equal(0, await Rows(kit, id));
    }

    [Fact]
    public async Task After_the_delay_exactly_one_mail_is_sent_and_the_row_is_gone()
    {
        await using var kit = await AppKit.StartAsync(background: false);
        var (id, token) = await kit.AddPersonAsync("anna-send", "member");
        var account = await kit.AddAccountAsync(id);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var queued = await RunAs(kit, token, new QueueSend(clock, kit.App.Services), Msg(text: "Ein Gruss") with { Files = [new OutgoingFile("a.txt", "text/plain", [1, 2, 3])] });
        Assert.True(queued.Ok);
        var fake = new FakeMailServer();
        var factory = new FakeMailServerFactory(fake);
        factory.Connect(id, account.Id);
        var worker = Worker(kit, factory, clock);
        clock.Now = clock.Now.AddSeconds(5);
        Assert.Equal(0, await worker.RunOnceAsync(CancellationToken.None));          // still inside the ten seconds
        Assert.Empty(fake.Sent);
        clock.Now = clock.Now.AddSeconds(6);
        Assert.Equal(1, await worker.RunOnceAsync(CancellationToken.None));
        Assert.Equal(0, await worker.RunOnceAsync(CancellationToken.None));
        var sent = Assert.Single(fake.Sent);
        Assert.Equal(new[] { "anna@example.com" }, sent.To.ToArray());
        Assert.Equal("Ein Gruss", sent.Text);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(sent.Files).Data);
        Assert.Equal(0, await Rows(kit, id));
        // and the Undo of a mail that has left is refused
        clock.Now = clock.Now.AddSeconds(1);
        Assert.False((await RunAs(kit, token, new UndoSend(clock), queued.Value)).Ok);
    }

    [Fact]
    public async Task Nobody_can_undo_the_outbox_of_another_person()
    {
        await using var kit = await AppKit.StartAsync();
        var (anna, annaToken) = await kit.AddPersonAsync("anna-own", "member");
        var (_, otherToken) = await kit.AddPersonAsync("bert-other", "member");
        await kit.AddAccountAsync(anna);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var queued = await RunAs(kit, annaToken, new QueueSend(clock, kit.App.Services), Msg());
        var refused = await RunAs(kit, otherToken, new UndoSend(clock), queued.Value);
        Assert.False(refused.Ok);
        Assert.Equal(ErrorKind.NotFound, refused.Error!.Kind);
        Assert.Equal(1, await Rows(kit, anna));
    }

    [Fact]
    public async Task A_viewer_cannot_queue_a_mail()
    {
        await using var kit = await AppKit.StartAsync();
        var (id, token) = await kit.AddPersonAsync("vera-viewer", "viewer");
        Assert.False((await RunAs(kit, token, new QueueSend(TimeProvider.System, kit.App.Services), Msg())).Ok);
        Assert.Equal(0, await Rows(kit, id));
    }

    [Fact]
    public async Task A_header_with_CR_or_LF_is_refused_and_nothing_is_stored()
    {
        await using var kit = await AppKit.StartAsync();
        var (id, token) = await kit.AddPersonAsync("anna-header", "member");
        Assert.False((await RunAs(kit, token, new QueueSend(TimeProvider.System, kit.App.Services), Msg(subject: "Hallo\r\nBcc: spy@example.com"))).Ok);
        Assert.False((await RunAs(kit, token, new QueueSend(TimeProvider.System, kit.App.Services), Msg(to: "a@example.com\nBcc: spy@example.com"))).Ok);
        Assert.Equal(0, await Rows(kit, id));
    }

    [Fact]
    public void The_checks_name_every_wrong_field()
    {
        Assert.True(ComposeChecks.Check(Msg(), requireTo: true).Ok);
        Assert.False(ComposeChecks.Check(Msg(subject: "a\nb"), true).Ok);
        Assert.False(ComposeChecks.Check(Msg(subject: "a\rb"), true).Ok);
        Assert.False(ComposeChecks.Check(Msg(to: "no-at-sign"), true).Ok);
        Assert.False(ComposeChecks.Check(Msg(to: "a@b@example.com"), true).Ok);
        Assert.False(ComposeChecks.Check(Msg(to: "@example.com"), true).Ok);
        var many = Msg() with { To = [.. Enumerable.Range(0, 101).Select(i => $"p{i}@example.com")] };
        Assert.False(ComposeChecks.Check(many, true).Ok);
        Assert.True(ComposeChecks.Check(many with { To = [.. many.To.Take(100)] }, true).Ok);
        Assert.False(ComposeChecks.Check(Msg() with { To = [] }, requireTo: true).Ok);
        Assert.True(ComposeChecks.Check(Msg() with { To = [] }, requireTo: false).Ok);
        Assert.Equal("anna@example.com", ComposeChecks.AddressOf("Anna Beispiel <anna@example.com>"));
    }

    private static async Task<(FakeMailServer Fake, ComposeModel Model, ServiceProvider Services)> Setup(AppKit kit, Guid person)
    {
        var account = await kit.AddAccountAsync(person);
        var fake = new FakeMailServer();
        fake.Add("INBOX", "Anna Beispiel <anna@example.com>", "Sommerfest", "Hallo Max\nWir kommen.");
        var factory = new FakeMailServerFactory(fake);
        factory.Connect(person, account.Id);
        var sp = new ServiceCollection().AddSingleton<IMailServerFactory>(factory).AddSingleton(kit.App.Services.GetRequiredService<AccountStore>()).BuildServiceProvider();
        return (fake, new ComposeModel(sp), sp);
    }

    [Fact]
    public async Task A_reply_is_refused_when_the_number_names_another_mail_than_the_list_showed()
    {
        await using var kit = await AppKit.StartAsync();
        var (id, token) = await kit.AddPersonAsync("max-other", "member");
        var (_, model, sp) = await Setup(kit, id);
        await using var _services = sp;
        var account = (await sp.GetRequiredService<AccountStore>().ListAsync(id, TestContext.Current.CancellationToken))[0].Id;
        await kit.App.Services.GetRequiredService<DataSources>().Write.ExecAsync(
            "insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, subject, date) values ($1, $2, 'INBOX', 1, 'another mail', 'Kita', now())", TestContext.Current.CancellationToken, id, account);
        Assert.Equal("mail.not_found", (await RunAs(kit, token, model, new ComposeRequest(ComposeRequest.Reply, "INBOX", 1))).Error!.Code);
    }

    [Fact]
    public async Task A_reply_fills_the_recipient_the_Re_subject_and_the_quote()
    {
        await using var kit = await AppKit.StartAsync();
        var (id, token) = await kit.AddPersonAsync("max-reply", "member");
        var (fake, model, sp) = await Setup(kit, id);
        await using var _services = sp;
        var reply = await RunAs(kit, token, model, new ComposeRequest(ComposeRequest.Reply, "INBOX", 1));
        Assert.True(reply.Ok);
        Assert.Equal(new[] { "Anna Beispiel <anna@example.com>" }, reply.Value.To.ToArray());
        Assert.Empty(reply.Value.Cc);
        Assert.Equal("Re: Sommerfest", reply.Value.Subject);
        Assert.Matches(@"Am \d\d\.\d\d\.\d{4} um \d\d:\d\d schrieb Anna Beispiel:", reply.Value.Text);
        Assert.Contains("> Hallo Max", reply.Value.Text);
        Assert.Contains("> Wir kommen.", reply.Value.Text);
        Assert.False(fake.Mails[0].Seen);          // reading for a reply does not mark the mail as read

        var all = await RunAs(kit, token, model, new ComposeRequest(ComposeRequest.ReplyAll, "INBOX", 1));
        Assert.Equal(new[] { "max@example.com" }, all.Value.Cc.ToArray());
        var forward = await RunAs(kit, token, model, new ComposeRequest(ComposeRequest.Forward, "INBOX", 1));
        Assert.Empty(forward.Value.To);
        Assert.Equal("Fwd: Sommerfest", forward.Value.Subject);
        Assert.Contains("> Hallo Max", forward.Value.Text);
    }

    [Fact]
    public async Task A_draft_goes_to_SaveDraftAsync_and_not_to_the_outbox()
    {
        await using var kit = await AppKit.StartAsync();
        var (id, token) = await kit.AddPersonAsync("max-draft", "member");
        var (fake, _, sp) = await Setup(kit, id);
        await using var _services = sp;
        var saved = await RunAs(kit, token, new SaveDraft(sp), Msg(subject: "Entwurf") with { To = [] });
        Assert.True(saved.Ok);
        var draft = Assert.Single(fake.Drafts);
        Assert.Equal("Entwurf", draft.Subject);
        Assert.Empty(fake.Sent);
        Assert.Equal(0, await Rows(kit, id));
    }

    [Fact]
    public async Task A_failed_draft_shows_the_form_again_with_everything_typed()
    {
        // the factory has no connection for the account, so saving the draft fails with "not connected" (an error without a field)
        await using var kit = await AppKit.StartAsync(services: s => s.AddSingleton<IMailServerFactory>(new FakeMailServerFactory(new FakeMailServer())));
        var (id, token) = await kit.AddPersonAsync("max-keep", "member");
        await kit.AddAccountAsync(id);

        var page = await kit.Client.SendAsync(kit.Get("/compose", token));
        var formToken = System.Text.RegularExpressions.Regex.Match(await page.Content.ReadAsStringAsync(), "name=\"_token\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(formToken);
        var post = new HttpRequestMessage(HttpMethod.Post, "/compose")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["_token"] = formToken, ["act"] = "draft", ["to"] = "anna@example.com", ["subject"] = "Behalte mich", ["text"] = "Mein langer Text"
            })
        };
        post.Headers.Add("Cookie", kit.Get("/compose", token).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        var response = await kit.Client.SendAsync(post);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Behalte mich", html);
        Assert.Contains("Mein langer Text", html);
        Assert.Contains("anna@example.com", html);
    }
}
