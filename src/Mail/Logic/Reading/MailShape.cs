using System.Text.RegularExpressions;
using Mail.Data.Mailbox;
using Mail.Tools;
using Base.Web.Net;

namespace Mail.Reading;

/// <summary>How a mail is shown: its plain text, or (HTML that plain text does not show well) the locked frame.</summary>
public static partial class MailShape
{
    [GeneratedRegex(@"<(table|img|picture|svg|style|video|v:image)\b|background-image", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Rich();

    [GeneratedRegex(@"cid:([^""'<>\s()]{1,250})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ContentIds();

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
    /// <param name="put">What stands for a picture in the text; default its <c>data:</c> address. The limit counts the <c>data:</c> address either way.</param>
    public static string WithPictures(string html, IReadOnlyList<InlinePicture> pictures, Func<InlinePicture, string>? put = null)
    {
        if (pictures.Count == 0) return html;
        var byId = new Dictionary<string, InlinePicture>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pictures) byId.TryAdd(p.ContentId, p);
        var written = new Dictionary<InlinePicture, (string Text, long Length, int Uses)>(ReferenceEqualityComparer.Instance);
        long length = html.Length;
        try
        {
            return ContentIds().Replace(html, m =>
            {
                if (!byId.TryGetValue(Uri.UnescapeDataString(m.Groups[1].Value), out var picture)) return m.Value;
                var grows = DataLength(picture.ContentType, picture.Data.Length) - m.Length;
                var known = written.TryGetValue(picture, out var k) ? k : (Text: null!, Length: 0L, Uses: 0);
                if (known.Uses >= MaxUses || length + grows > MaxWithPictures) return m.Value;
                var text = known.Text ?? put?.Invoke(picture) ?? "data:" + picture.ContentType + ";base64," + Convert.ToBase64String(picture.Data);
                written[picture] = (text, known.Length, known.Uses + 1);
                length += grows;
                return text;
            });
        }
        catch (RegexMatchTimeoutException) { return html; }
    }

    /// <summary>The HTML with marks where its own pictures belong: the answer writes them into it a piece at a time (base's <c>LockedHtml.Answer</c>), so no text and no buffer as large as the pictures is made.</summary>
    public static MarkedMail Marked(string html, IReadOnlyList<InlinePicture> pictures)
    {
        var mark = NewMark();
        var list = new List<OutsidePicture>();
        var marked = WithPictures(html, pictures, picture =>
        {
            list.Add(new OutsidePicture(picture.Data, picture.ContentType));
            return mark + (list.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
        });
        return new MarkedMail(marked, mark, list);
    }

    // a mail cannot know it
    internal static string NewMark() => "data:,mail-" + Guid.NewGuid().ToString("N") + "-";

    /// <summary>How long the <c>data:</c> address of a picture is.</summary>
    internal static long DataLength(string type, int bytes) => 13L + type.Length + (bytes + 2L) / 3 * 4;
}
