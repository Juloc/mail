using System.Net;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Integrations;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>Unsubscribing (DECISIONS 65): one click over https and nowhere private, else a mail, else the link; only what a stranger's headers may safely ask for.</summary>
public sealed class UnsubscribeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Sender = "news@example.com";
    private const string Signed = "mx.google.com; dkim=pass header.i=@example.com header.s=s1; spf=pass smtp.mailfrom=example.com";

    [Theory]
    [InlineData(Signed, true)]
    [InlineData("mx.google.com;\r\n\tdkim=pass (2048-bit key) header.i=@example.com", true)]
    [InlineData("mx.google.com; dkim=pass header.i=@mailer.example.net", false)]          // somebody's signature, not the sender's
    [InlineData(null, false)]
    [InlineData("mx.google.com; dkim=fail header.i=@example.com", false)]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=example.com", false)]
    [InlineData("mx.example.net; dkim=pass header.i=@example.com", false)]
    [InlineData("mx.google.com; dkim=fail (but says dkim=pass) header.i=@example.com", false)]
    [InlineData("mx.google.com; dkim=fail reason=\"x; dkim=pass\"", false)]
    [InlineData("mx.google.com; dkim=passed", false)]
    [InlineData("", false)]
    [InlineData("mx.google.com; dkim=fail header.i=@example.com; dmarc=pass header.from=example.com", false)]
    public void One_click_needs_a_good_signature_of_the_senders_own_domain(string? header, bool oneClick) =>
        Assert.Equal(oneClick, UnsubscribeHeader.Read("<https://example.com/u>", "List-Unsubscribe=One-Click", header, Sender).OneClick);

    [Theory]
    [InlineData(null)]
    [InlineData("mx.google.com; dkim=fail header.i=@example.com")]
    public async Task Without_a_good_signature_no_request_is_sent(string? authentication)
    {
        // what a sender forges lies below the server's own header and never reaches here: only the topmost is read (MailKitServerTests)
        var (k, asked, id) = await StartAsync("<https://example.com/u>, <mailto:leave@example.com>", "List-Unsubscribe=One-Click");
        await using var _k = k;
        k.Server.ListHeadersOf[id] = k.Server.ListHeadersOf[id] with { Authentication = authentication };
        Assert.Equal(Unsubscribed.Mail, (await UnsubscribeAsync(k)).Value.How);
        k.Server.ListHeadersOf[id] = new ListHeaders("<https://example.com/u>", "List-Unsubscribe=One-Click", authentication);
        Assert.Equal((Unsubscribed.Link, "https://example.com/u"), ((await UnsubscribeAsync(k)).Value.How, (await UnsubscribeAsync(k)).Value.Link));
        Assert.Empty(asked);
    }

    private sealed class Answer(HttpStatusCode status, List<string> asked) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            asked.Add($"{request.Method} {request.RequestUri} {await request.Content!.ReadAsStringAsync(ct)}");
            var answer = new HttpResponseMessage(status);
            answer.Headers.Location = new Uri("https://elsewhere.example.com/");
            return answer;
        }
    }

    [Theory]
    [InlineData("<https://example.com/u?x=1>, <mailto:leave@example.com?subject=stop%20it&body=bye>", "List-Unsubscribe=One-Click", "https://example.com/u?x=1", true, "leave@example.com", "stop it", "bye")]
    [InlineData("<http://example.com/u>", "List-Unsubscribe=One-Click", null, false, null, null, null)]
    [InlineData("<https://user@example.com/u>", null, null, false, null, null, null)]
    [InlineData("<mailto:a@example.com,b@example.com>", null, null, false, null, null, null)]
    [InlineData("<mailto:leave@example.com?bcc=other@example.com&subject=a%0D%0ABcc:%20x@example.com>", null, null, false, "leave@example.com", "a  Bcc: x@example.com", "unsubscribe")]
    [InlineData("https://example.com/u", null, null, false, null, null, null)]
    public void Only_safe_ways_are_read(string header, string? post, string? link, bool oneClick, string? to, string? subject, string? text)
    {
        var ways = UnsubscribeHeader.Read(header, post, Signed, Sender);
        Assert.Equal((link, oneClick), (ways.Link?.AbsoluteUri, ways.OneClick));
        Assert.Equal((to, subject, text), (ways.Mail?.To, ways.Mail?.Subject, ways.Mail?.Text));
    }

    [Fact]
    public async Task A_one_click_request_is_refused_over_http_and_to_private_addresses_and_a_redirect_is_no_yes()
    {
        var real = new UnsubscribePost();
        Assert.False(await real.SendAsync(new Uri("http://example.com/u"), Ct));
        foreach (var address in new[] { "https://127.0.0.1/u", "https://[::1]/u", "https://192.168.1.1/u", "https://10.0.0.1/u", "https://localhost/u" })
            Assert.False(await real.SendAsync(new Uri(address), Ct), address);
        var asked = new List<string>();
        Assert.False(await new UnsubscribePost(() => new Answer(HttpStatusCode.Found, asked)).SendAsync(new Uri("https://example.com/u"), Ct));
        Assert.Equal(["POST https://example.com/u List-Unsubscribe=One-Click"], asked);          // once: the redirect is not followed
    }

    private static async Task<(GroupKit Kit, List<string> Asked, string Id)> StartAsync(string? unsubscribe, string? post, HttpStatusCode status = HttpStatusCode.OK)
    {
        var asked = new List<string>();
        var k = await GroupKit.StartAsync(s => s.AddSingleton(new UnsubscribePost(() => new Answer(status, asked))));
        var id = await k.AddAsync($"Shop <{Sender}>", "News", unsubscribable: true);
        k.Server.ListHeadersOf[id] = new ListHeaders(unsubscribe, post, Signed);
        return (k, asked, id);
    }

    /// <summary>The question, then the press with what it showed.</summary>
    private static async Task<Result<UnsubscribeResult>> UnsubscribeAsync(GroupKit k, string sender = Sender, string? session = null, string? way = null)
    {
        var asked = await k.CallAsync<ReadUnsubscribe, UnsubscribeInput, UnsubscribePreview>(new UnsubscribeInput(sender, way), session);
        if (!asked.Ok) return asked.Error!;
        return await k.CallAsync<UnsubscribeSender, UnsubscribeInput, UnsubscribeResult>(new UnsubscribeInput(sender, asked.Value.Way, asked.Value.Shown), session);
    }

    private static Task<long> OutboxAsync(GroupKit k) => k.Data.Write.ScalarAsync<long>("select count(*) from mail_outbox where owner_id = $1", Ct, k.Owner);

    [Fact]
    public async Task One_click_is_used_where_offered_and_kept_for_the_page()
    {
        var (k, asked, _) = await StartAsync("<https://example.com/u>, <mailto:leave@example.com>", "List-Unsubscribe=One-Click");
        await using var _k = k;
        var done = await UnsubscribeAsync(k, "News@Example.com");
        Assert.Equal((Unsubscribed.OneClick, null), (done.Value.How, done.Value.Link));
        Assert.NotNull(done.Value.At);
        Assert.Single(asked);
        Assert.Equal(0, await OutboxAsync(k));
        await k.LookAsync();
        var senders = (await k.CallAsync<ReadTidySenders, GroupQuery, SendersView>(new GroupQuery(Groups.Newsletters))).Value.Senders;
        Assert.NotNull(Assert.Single(senders).Unsubscribed);
    }

    [Fact]
    public async Task A_refused_click_tries_nothing_else_and_the_mail_is_its_own_question()
    {
        var (k, asked, id) = await StartAsync("<https://example.com/u>, <mailto:leave@example.com?subject=stop>", "List-Unsubscribe=One-Click", HttpStatusCode.Found);
        await using var _k = k;
        Assert.Equal("tidy.unsubscribe_refused", (await UnsubscribeAsync(k)).Error!.Code);
        Assert.Single(asked);
        Assert.Equal(0, await OutboxAsync(k));
        Assert.Equal(Unsubscribed.Mail, (await UnsubscribeAsync(k, way: Unsubscribed.Mail)).Value.How);
        Assert.Single(asked);
        Assert.Equal(1, await OutboxAsync(k));

        k.Server.ListHeadersOf[id] = new ListHeaders("<https://example.com/page>", null);
        var link = (await UnsubscribeAsync(k)).Value;
        Assert.Equal((Unsubscribed.Link, "https://example.com/page", null), (link.How, link.Link, link.At));
        Assert.Single(asked);          // a link without one click is never asked by Mail

        k.Server.ListHeadersOf[id] = new ListHeaders("<http://example.com/page>", null);
        Assert.Equal("tidy.no_unsubscribe", (await UnsubscribeAsync(k)).Error!.Code);
    }

    [Fact]
    public async Task The_approval_of_a_tool_call_shows_all_of_it_and_a_newer_mail_refuses_it()
    {
        var (k, asked, _) = await StartAsync("<mailto:leave@example.com?subject=stop&body=please%20stop>", null);
        await using var _k = k;
        await using var tx = await SqlTx.BeginAsync(k.Data.Write, Ct);
        var bearer = (await new AccessTokenStore(k.Data.Write).CreateAsync(tx, k.Owner, k.Owner, "test token", 30, false, DateTimeOffset.UtcNow, Ct))!.Token;
        await tx.CommitAsync(Ct);

        var (_, read) = await ToolHarness.CallAsync(k.Kit, bearer, "read_unsubscribe", new { sender = Sender });
        var shown = ToolHarness.P(read, "shown")!.GetValue<string>();
        var call = new { sender = Sender, way = ToolHarness.P(read, "way")!.GetValue<string>(), shown };
        var (isError, refused) = await ToolHarness.CallAsync(k.Kit, bearer, "unsubscribe_sender", call);
        Assert.True(isError);
        Assert.Equal("approval_needed", ToolHarness.P(refused, "error")!.GetValue<string>());
        var card = ToolHarness.P(refused, "preview");
        Assert.Equal(("leave@example.com", "stop", "please stop"),
            (ToolHarness.P(card, "target")!.GetValue<string>(), ToolHarness.P(card, "subject")!.GetValue<string>(), ToolHarness.P(card, "text")!.GetValue<string>()));
        // without what was shown no yes is asked for: there is no card
        Assert.Null(ToolHarness.P((await ToolHarness.CallAsync(k.Kit, bearer, "unsubscribe_sender", new { sender = Sender })).Body, "preview"));

        var newer = await k.AddAsync($"Shop <{Sender}>", "News again", unsubscribable: true, days: 10);
        k.Server.ListHeadersOf[newer] = new ListHeaders("<mailto:other@example.net>", null);
        // the yes given to the first card runs this call: it is refused and nothing is sent
        var run = await k.CallAsync<UnsubscribeSender, UnsubscribeInput, UnsubscribeResult>(new UnsubscribeInput(Sender, call.way, shown));
        Assert.Equal("tidy.unsubscribe_changed", run.Error!.Code);
        Assert.Equal(0, await OutboxAsync(k));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task Spam_is_never_answered_and_another_persons_sender_is_unknown()
    {
        var (k, asked, _) = await StartAsync("<https://example.com/u>", "List-Unsubscribe=One-Click");
        await using var _k = k;
        var (_, session) = await k.Kit.AddPersonAsync("Ben Test", "member");
        Assert.Equal("tidy.sender_not_found", (await UnsubscribeAsync(k, session: session)).Error!.Code);
        await k.AddAsync("Bad <bad@example.net>", "Win", folder: GroupKit.Spam);
        Assert.Equal("tidy.sender_not_found", (await UnsubscribeAsync(k, "bad@example.net")).Error!.Code);
        Assert.Empty(asked);
    }
}
