using Base.Ui;

namespace Mail.Places;

/// <summary>
/// What is not there any more (a mail or folder that left, a mailbox that does not answer) is no page of its own: the person goes to the list they came from, or to the inbox, and the list says it in words above its rows.
/// The address carries only which of these it was, so it cannot make the page say anything else.
/// </summary>
internal static class Gone
{
    public const string Mail = "mail", Folder = "folder", NoAnswer = "noanswer";

    /// <summary>The list to go to: <paramref name="from"/> when it is a list of mail of this app, else the inbox.</summary>
    public static string To(string from, string what)
    {
        var path = from.Split('?')[0];
        var list = Place.All.Any(p => p.Path == path) || path.StartsWith("/box/", StringComparison.Ordinal) ? from : "/";
        return list + (list.Contains('?') ? "&" : "?") + "gone=" + what;
    }

    public static IComponent? Notice(PageContext c) => c.Query("gone") is var what && what is Mail or Folder or NoAnswer ? Base.Ui.Notice.Warn("gone." + what) : null;
}
