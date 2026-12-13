using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Mail.Data.Mailbox;

namespace Mail.Tools;

/// <summary>
/// What every tool of slice C shares: opening the person's mailbox through <see cref="IMailServerFactory"/> (never the server itself), the one error for "no mailbox", and the plain-text view of a mail.
/// The factory is asked for at the moment of the call, not at the start, so the app starts whatever registers it (slice A in the app, the fake in a test).
/// </summary>
internal static partial class MailAccess
{
    /// <summary>The longest text of a mail a read tool hands out (the tool door cuts every answer at 32000 characters anyway).</summary>
    public const int MaxText = 20_000;

    public static Error NotConnected => Error.Conflict("mail.not_connected", "No mailbox is connected for this person.");

    /// <summary>The person's mailbox, or null when none is connected (or the app has no factory yet).</summary>
    public static async ValueTask<IMailServer?> OpenAsync(IServiceProvider services, Guid ownerId, CancellationToken ct) =>
        services.GetService(typeof(IMailServerFactory)) is IMailServerFactory factory ? await factory.OpenAsync(ownerId, ct) : null;

    /// <summary>The header of one mail, or null when the folder holds no mail with that UID (asked for just this one: the list since the UID before it, one entry).</summary>
    public static async Task<MailHeader?> FindAsync(IMailServer server, string folderId, uint uid, CancellationToken ct)
    {
        if (uid == 0) return null;
        var found = await server.HeadersAsync(folderId, uid - 1, 1, ct);
        return found.FirstOrDefault(h => h.Uid == uid && h.FolderId == folderId);
    }

    /// <summary>The text of a mail for a model: the plain part, else the HTML part with its tags taken out. Never longer than <see cref="MaxText"/>.</summary>
    public static (string Text, bool Cut) PlainText(MailBody body)
    {
        var text = body.Text ?? (body.Html is null ? "" : FromHtml(body.Html));
        return text.Length > MaxText ? (text[..MaxText], true) : (text, false);
    }

    private static string FromHtml(string html)
    {
        var s = Dropped().Replace(html, " ");
        s = Breaks().Replace(s, "\n");
        s = Tags().Replace(s, "");
        s = WebUtility.HtmlDecode(s);
        return Blanks().Replace(s, "\n\n").Trim();
    }

    [GeneratedRegex(@"<(script|style|head)\b.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Dropped();

    [GeneratedRegex(@"<(br|/p|/div|/li|/tr|/h[1-6])\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Breaks();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t\r]*\n(?:[ \t\r]*\n)+", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Blanks();
}
