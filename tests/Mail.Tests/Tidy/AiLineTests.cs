using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Base.Web;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>The tiles page says why the AI cannot work, with the key that helps, and tidying goes on without it.</summary>
public sealed partial class AiLineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Without = "auch ohne KI";

    [GeneratedRegex("name=\"_token\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    private static async Task<GroupKit> StartAsync(bool connected = true, bool enabled = true, int usedToday = 0)
    {
        var k = await GroupKit.StartAsync();
        await k.AddAsync("News <news@example.com>", "Rundbrief", unsubscribable: true);
        await k.AddAsync("Shop <shop@example.com>", "Angebot");
        if (connected) await k.Kit.App.Services.GetRequiredService<HubKeyStore>().SaveAiAsync("https://ai.example.com", null, "made-up-key", Ct);
        if (enabled) await k.Data.Write.ExecAsync("insert into user_settings (user_id, key, value) values ($1, 'ai.enabled', 'true'::jsonb)", Ct, k.Owner);
        for (var day = -1; day <= 1 && usedToday > 0; day++)          // whatever zone the day is counted in
            await k.Data.Write.ExecAsync("insert into ai_calls (user_id, day, calls) values ($1, $2, $3)", Ct, k.Owner, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(day)), usedToday);
        return k;
    }

    private static async Task<string> PageAsync(GroupKit k)
    {
        var answer = await k.Kit.Client.SendAsync(k.Kit.Get("/tidy", k.Session), Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Not_connected_says_so_and_the_look_through_still_runs_without_the_AI()
    {
        await using var k = await StartAsync(connected: false);
        k.Ai.Fails = new Error(ErrorKind.Unavailable, "ai_off", "off");
        var html = await PageAsync(k);
        Assert.Contains("noch nicht mit der KI verbunden", html);
        Assert.Contains(Without, html);
        Assert.Contains("name=\"do\" value=\"look\"", html);

        var post = new HttpRequestMessage(HttpMethod.Post, "/tidy") { Content = new FormUrlEncodedContent([new("do", "look"), new("_token", Token().Match(html).Groups[1].Value)]) };
        post.Headers.Add("Cookie", k.Kit.Get("/", k.Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        Assert.Equal(HttpStatusCode.SeeOther, (await k.Kit.Client.SendAsync(post, Ct)).StatusCode);
        await k.WorkAsync();
        Assert.Equal(["Rundbrief"], (await k.ProposedAsync())[Groups.Newsletters]);
    }

    [Fact]
    public async Task The_persons_switch_off_gives_the_key_to_it()
    {
        await using var k = await StartAsync(enabled: false);
        var html = await PageAsync(k);
        Assert.Contains("Die KI ist für dich ausgeschaltet.", html);
        Assert.Contains("href=\"/settings/ai\"", html);
        Assert.Contains(Without, html);
    }

    [Fact]
    public async Task Todays_limit_used_up_is_said()
    {
        await using var k = await StartAsync(usedToday: 20);
        var html = await PageAsync(k);
        Assert.Contains("Das KI-Limit für heute ist aufgebraucht.", html);
        Assert.Contains(Without, html);
    }

    [Theory]
    [InlineData("ai_limit", "Das KI-Limit für heute ist aufgebraucht.")]
    [InlineData("ai_used_up", "Das Budget der KI ist vorerst aufgebraucht.")]
    [InlineData("ai_unavailable", "Freigabe oder ein Standardmodell")]          // also the hub's "no default model" and "not permitted", which base answers with this one code
    [InlineData("ai_failed", "Die KI hat keine brauchbare Antwort gegeben.")]
    public async Task A_look_through_that_ended_with_an_error_says_which(string code, string words)
    {
        await using var k = await StartAsync();
        Assert.DoesNotContain(Without, await PageAsync(k));          // nothing to say while the AI can work
        k.Ai.Fails = new Error(ErrorKind.Unavailable, code, "made up");
        await k.LookAsync();
        var html = await PageAsync(k);
        Assert.Contains(words, html);
        Assert.Contains(Without, html);
        Assert.Contains("name=\"do\" value=\"look\"", html);
    }

    [Fact]
    public async Task Mails_own_calls_a_day_used_up_are_said_too()
    {
        await using var k = await StartAsync();
        for (var i = 0; i < LookRound.CallsPerDay; i++) await k.Data.Write.ExecAsync("insert into mail_look_call (owner_id, made) values ($1, now())", Ct, k.Owner);
        var look = await k.LookAsync();
        Assert.Equal((0, "ai_limit"), (look.Calls, look.Error));
        Assert.Contains("Das KI-Limit für heute ist aufgebraucht.", await PageAsync(k));
        Assert.Equal(0, k.Ai.Calls);
    }

    [Fact]
    public async Task The_tiles_the_notices_and_the_bar_are_named_parts()
    {
        await using var k = await StartAsync();
        var html = await PageAsync(k);
        foreach (var part in new[] { "tidy-notices", "tidy-tiles", "tidy-bar" }) Assert.Contains("data-swap=\"" + part + "\"", html);
    }
}
