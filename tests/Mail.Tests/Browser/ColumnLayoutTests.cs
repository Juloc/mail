using Base.Core;
using Base.Service;
using Mail.Tests.Reading;

namespace Mail.Tests.Browser;

/// <summary>The left column stands at the same pixels with and without an opened mail: name, search field, keys and first row, with the pane at the right and below, on a wide and a very wide window. Made-up mail only (SEC-06).</summary>
public sealed class ColumnLayoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Places = """
        JSON.stringify(['.split-side > .split-title', '.split-side .fb-search input', '.split-side .view-menu button, .split-side .view-menu summary', '.split-side .split-list a.row']
          .map((s) => { const e = document.querySelector(s); if (!e) return s + ' missing'; const r = e.getBoundingClientRect(); return [Math.round(r.x), Math.round(r.y), Math.round(r.width), Math.round(r.height)].join(' '); }))
        """;

    [Fact]
    public async Task The_column_does_not_move_when_a_mail_is_opened()
    {
        Assert.SkipWhen(Chromium.Program() is null, "No Chromium on this machine.");
        await using var kit = await ReadingKit.StartAsync(listen: true);
        var a = await kit.PersonAsync("Anna Layout");
        var mail = a.Server.InThread("th-1", "INBOX", "Ben Muster <ben@example.com>", "A made-up subject that is long enough to be cut in the row", "made-up words", date: DateTimeOffset.UtcNow.AddMinutes(-5));
        await kit.SyncAsync(a);
        var origin = kit.Kit.App.Urls.First();
        await using var browser = (await Chromium.StartAsync(Ct))!;
        await browser.SignInAsync(origin, Cookies.SessionName(new AppId(MailHost.AppIdValue), https: false), a.Token, Ct);

        foreach (var pane in new[] { "right", "below" })
        {
            await browser.OpenAsync(origin + "/?pane=" + pane, 1440, 900, Ct);
            foreach (var (width, height) in new[] { (1440, 900), (2560, 1300) })
            {
                await browser.OpenAsync(origin + "/", width, height, Ct);
                var alone = (await browser.AskAsync(Places, Ct)).GetString()!;
                await browser.OpenAsync(origin + ReadingKit.Address(a, mail.GmailId) + "?from=%2F", width, height, Ct);
                var beside = (await browser.AskAsync(Places, Ct)).GetString()!;
                Assert.DoesNotContain("missing", alone);
                Assert.Equal($"{pane} {width}: {alone}", $"{pane} {width}: {beside}");
            }
        }
    }
}
