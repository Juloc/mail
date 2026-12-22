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

    /// <summary>How long the HTML with its pictures inside may get, in characters (about 8 MB as it is sent).</summary>
    public const int MaxWithPictures = 8 * 1024 * 1024;

    /// <summary>How often one picture of a mail is put into its HTML.</summary>
    private const int MaxUses = 2;

    /// <summary>
    /// The HTML with each <c>cid:</c> picture of the mail as a <c>data:</c> picture, which is all the locked frame's policy lets through. A mail may name one picture thousands of times, so each is put in at most twice
    /// and the whole never grows past <see cref="MaxWithPictures"/>: what does not fit stays as <c>cid:</c>. Of two pictures with the same content id the first counts.
    /// </summary>
    public static string WithPictures(string html, IReadOnlyList<InlinePicture> pictures)
    {
        if (pictures.Count == 0) return html;
        var byId = new Dictionary<string, InlinePicture>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pictures) byId.TryAdd(p.ContentId, p);
        var written = new Dictionary<InlinePicture, (string Data, int Uses)>(ReferenceEqualityComparer.Instance);
        long length = html.Length;
        try
        {
            return ContentIds().Replace(html, m =>
            {
                if (!byId.TryGetValue(Uri.UnescapeDataString(m.Groups[1].Value), out var picture)) return m.Value;
                var (data, uses) = written.TryGetValue(picture, out var known) ? known : ("data:" + picture.ContentType + ";base64," + Convert.ToBase64String(picture.Data), 0);
                var grows = data.Length - m.Length;
                if (uses >= MaxUses || length + grows > MaxWithPictures) return m.Value;
                written[picture] = (data, uses + 1);
                length += grows;
                return data;
            });
        }
        catch (RegexMatchTimeoutException) { return html; }
    }
}
