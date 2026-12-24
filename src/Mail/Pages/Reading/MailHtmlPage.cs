using Base.Core;
using Base.Ui;
using Base.Web.Files;

namespace Mail.Reading;

/// <summary>
/// The HTML of one mail for its locked frame on the reading page: base's <see cref="LockedHtml"/> sends it with a policy that lets nothing run, whatever the mail holds. The person's session and permission are checked first, and the mail is
/// found by its id in the person's own account only. It comes from <see cref="HtmlStore"/> (the page has just read it) or, when that has it no more, from the mailbox again.
/// </summary>
// The budget is declared because a mail the store has no more is read by an Execute service that opens the mailbox (PERF-02).
[Page("/mail/{account:guid}/{id}/html", "mail.read"), Budget(Trips = 4, Kb = 4096)]
public sealed class MailHtmlPage(ReadMailHtml read) : Page
{
    /// <summary><c>pictures=1</c>: the server fetches the pictures from outside and puts them into the HTML.</summary>
    public const string PicturesParam = "pictures";

    public static string Address(Guid account, string id) => "/mail/" + account.ToString("D") + "/" + Uri.EscapeDataString(id) + "/html";

    public override async ValueTask Load(PageContext c)
    {
        var html = await c.Run(read, new MailHtmlQuery(c.RouteGuid("account") ?? Guid.Empty, c.Route("id") ?? "", c.Query(PicturesParam) == "1"));
        if (!html.Ok) { c.Fail(html.Error!); return; }
        c.File(LockedHtml.Answer(html.Value, allowOutsideImages: false));          // the pictures are inside the HTML: the frame's policy lets nothing else in
    }

    public override void Define(PageBody page) { }
}
