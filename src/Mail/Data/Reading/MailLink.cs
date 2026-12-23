using Base.Service;

namespace Mail.Reading;

/// <summary>The addresses of the reading page, in one place.</summary>
public static class MailLink
{
    private static readonly string[] Lists = ["/", "/drafts", "/sent", "/starred", "/trash", "/coupons", "/tidy", "/tidy/labels"];

    /// <summary>The page of one mail of one account; <paramref name="from"/> is the list it is opened from (the way back), left out for the inbox's first page.</summary>
    public static string To(Guid account, string mailId, string from = "/") =>
        "/mail/" + account.ToString("D") + "/" + Uri.EscapeDataString(mailId) + (from == "/" ? "" : "?from=" + Uri.EscapeDataString(from));

    /// <summary>The way back from a page's <c>from</c>: only a list of this app, with its filter, search and place in it; anything else is the inbox (a query is never trusted).</summary>
    public static string Back(string? from) =>
        from is { Length: > 0 and <= 1000 } && RequestChecks.IsLocalPath(from) && (Lists.Contains(from.Split('?')[0]) || IsBox(from.Split('?')[0])) ? from : "/";

    // the shape of a folder's address; whether there is such a folder, and whose it is, the list says
    private static bool IsBox(string path) => path.Split('/') is ["", "box", { Length: > 0 }, { Length: > 0 }];

    /// <summary>The menu's place of a way back.</summary>
    public static string PlaceOf(string back) => back.Split('?')[0];

    /// <summary>Whether an id a list holds can be opened: Mail's lasting id, not the folder-and-number stand-in of a server without ids.</summary>
    public static bool CanOpen(string? mailId) => mailId is { Length: > 0 } && !mailId.Contains(':');
}
