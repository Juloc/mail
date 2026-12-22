using Base.Ui;
using Base.Web.Files;

namespace Mail.Reading;

/// <summary>
/// The download of one file of a mail, through the app: the person's session and permission first, the mail by its id in the person's own account, the part a file of exactly that mail. Always a download
/// (<c>Content-Disposition: attachment</c> with a cleaned name), the content type only from a short safe list, else <c>application/octet-stream</c>, <c>nosniff</c>, <c>private, no-store</c> (base's <see cref="FileAnswer"/>).
/// </summary>
// The budget is declared because the file is read by an Execute service that opens the mailbox: Mail's copy and the store of accounts with their own connections (PERF-02).
[Page("/mail/{account:guid}/{id}/file/{part}", "mail.read"), Budget(Trips = 4)]
public sealed class MailFilePage(ReadMailFile read) : Page
{
    private static readonly HashSet<string> SafeTypes = new(StringComparer.Ordinal)
    {
        "application/pdf", "application/zip", "text/plain", "text/csv", "text/calendar", "image/png", "image/jpeg", "image/gif", "image/webp", "audio/mpeg", "audio/mp4", "video/mp4",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation", "application/vnd.oasis.opendocument.text", "application/vnd.oasis.opendocument.spreadsheet",
    };

    public static string ServedType(string declared) => SafeTypes.Contains(declared.ToLowerInvariant()) ? declared.ToLowerInvariant() : "application/octet-stream";

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(read, new MailFileQuery(c.RouteGuid("account") ?? Guid.Empty, c.Route("id") ?? "", c.Route("part") ?? ""));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        c.File(FileAnswer.Bytes(result.Value.Data, ServedType(result.Value.ContentType), result.Value.Name));
    }

    public override void Define(PageBody page) { }
}
