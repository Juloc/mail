using Base.Core;
using Base.Ui;
using Base.Web.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace Mail.Reading;

/// <summary>
/// The HTML of one mail for its locked frame on the reading page: base's <see cref="LockedHtml"/> sends it with a policy that lets nothing run, whatever the mail holds. The person's session and permission are checked first, and the mail is
/// found by its id in the person's own account only. It comes from <see cref="HtmlStore"/> (the page has just read it) or, when that has it no more, from the mailbox again.
/// </summary>
// The budget is declared because a mail the store has no more is read by an Execute service that opens the mailbox (PERF-02).
[Page("/mail/{account:guid}/{id}/html", "mail.read"), Budget(Trips = 4, Kb = 4096)]
public sealed class MailHtmlPage(ReadMailHtml read, PictureBuilds builds) : Page
{
    /// <summary><c>pictures=1</c>: the server fetches the pictures from outside and puts them into the HTML.</summary>
    public const string PicturesParam = "pictures";

    public static string Address(Guid account, string id) => "/mail/" + account.ToString("D") + "/" + Uri.EscapeDataString(id) + "/html";

    public override async ValueTask Load(PageContext c)
    {
        var html = await c.Run(read, new MailHtmlQuery(c.RouteGuid("account") ?? Guid.Empty, c.Route("id") ?? "", c.Query(PicturesParam) == "1"));
        if (!html.Ok) { c.Fail(html.Error!); return; }
        var mail = html.Value!;
        // the pictures are written into the HTML: the frame's policy lets nothing else in
        var plain = mail.Own is { } own ? LockedHtml.Answer(own.Html, own.Mark, own.Pictures) : LockedHtml.Answer(mail.Html, allowOutsideImages: false);
        c.File(mail.Pictures is not { } with ? plain : new SentMail(LockedHtml.Answer(with.Html, with.Mark, with.Pictures), plain, builds));
    }

    public override void Define(PageBody page) { }
}

/// <summary>
/// Sends the mail with its pictures; when that fails before anything has left, or when <see cref="PictureBuilds.SentAtOnce"/> such answers are being written already, the mail without them. A reader on a bad line gets all of
/// it: 20 kB a second are enough, as the average after 60 seconds (Kestrel counts from the start: with 30 a reader taking 25 kB a second was cut after 32); one who takes less is ended, so its place comes free.
/// </summary>
public sealed class SentMail(IFileAnswer full, IFileAnswer plain, PictureBuilds builds) : IFileAnswer
{
    public const int SlowestBytesPerSecond = 20_000;
    public static readonly TimeSpan SlowestAfter = TimeSpan.FromSeconds(60);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        using var place = builds.TrySend();
        if (place is null) { await plain.ExecuteAsync(httpContext); return; }
        if (httpContext.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = new MinDataRate(SlowestBytesPerSecond, SlowestAfter);
        try { await full.ExecuteAsync(httpContext); }
        catch (Exception) when (!httpContext.Response.HasStarted && !httpContext.RequestAborted.IsCancellationRequested) { await plain.ExecuteAsync(httpContext); }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
