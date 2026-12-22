using System.Text.RegularExpressions;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Reading;

/// <summary>How a mail is shown: its plain text, or (HTML that plain text does not show well) the locked frame.</summary>
public static partial class MailShape
{
    [GeneratedRegex(@"<(table|img|picture|svg|style|video|v:image)\b|background-image", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Rich();

    [GeneratedRegex(@"cid:([^""'<>\s()]{1,250})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ContentIds();

    [GeneratedRegex(@"(src|srcset|background)\s*=\s*[""']?\s*(https?:)?//|url\(\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Outside();

    /// <summary>Whether the HTML names pictures that lie outside the mail: only then the page offers "Bilder laden". In doubt yes.</summary>
    public static bool HasOutsidePictures(string html)
    {
        try { return Outside().IsMatch(html); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>The HTML is what to show: there is no text part, or the HTML has a table, a picture or a style block. Simple HTML beside a text part is not: the text reads better and has its natural height.</summary>
    public static bool NeedsFrame(string? text, string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;
        if (string.IsNullOrWhiteSpace(text)) return true;
        try { return Rich().IsMatch(html); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>The mail as text (the text part, else the HTML without its tags), cut at <see cref="MailAccess.MaxText"/>. HTML that cannot be turned into text in time gives none.</summary>
    public static (string Text, bool Cut) TextOf(ThreadMail mail)
    {
        var text = string.IsNullOrWhiteSpace(mail.Text) ? null : mail.Text;
        try { return MailAccess.PlainText(new MailBody(mail.Header, mail.To, mail.Cc, text, mail.Html, [])); }
        catch (RegexMatchTimeoutException) { return ("", false); }
    }

    /// <summary>The HTML with each <c>cid:</c> picture of the mail as a <c>data:</c> picture, which is all the locked frame's policy lets through.</summary>
    public static string WithPictures(string html, IReadOnlyList<InlinePicture> pictures)
    {
        if (pictures.Count == 0) return html;
        var byId = pictures.ToDictionary(p => p.ContentId, p => "data:" + p.ContentType + ";base64," + Convert.ToBase64String(p.Data), StringComparer.OrdinalIgnoreCase);
        try { return ContentIds().Replace(html, m => byId.TryGetValue(Uri.UnescapeDataString(m.Groups[1].Value), out var data) ? data : m.Value); }
        catch (RegexMatchTimeoutException) { return html; }
    }
}
