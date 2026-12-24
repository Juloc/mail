using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Base.Web.Net;

namespace Mail.Reading;

// The pictures from outside that a mail's HTML shows, and the HTML with the fetched ones put in as data: pictures (DECISIONS 61). What this does not see is simply not loaded: the frame's policy lets only data: through.
public static partial class MailShape
{
    /// <summary>How long the HTML with its outside pictures inside may get, in characters (the 16 MB of pictures as base64, with the mail around them).</summary>
    public const int MaxWithOutside = 30 * 1024 * 1024;

    private const string Value = @"(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s""'>]+))";

    [GeneratedRegex(@"<!--.*?(?:-->|$)|<style(?<styletag>(?:[\s/](?:[^>""']|""[^""]*""|'[^']*')*)?)>(?<css>.*?)(?=</style|$)|<(?<name>[a-z][a-z0-9:-]*)(?<attrs>[\s/](?:[^>""']|""[^""]*""|'[^']*')*)?>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex Pieces();

    [GeneratedRegex(@"(?<name>[^\s""'/=<>]+)(?:\s*=\s*" + Value + ")?", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Attributes();

    [GeneratedRegex(@"url\(\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^""'()\s]+))\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"(?<![\w-])(?:width|height)\s*:\s*[012](?:\.\d+)?\s*(?:px|pt)?\s*(?:!\s*important\s*)?(?:;|$)|(?<![\w-])display\s*:\s*none|(?<![\w-])visibility\s*:\s*hidden|(?<![\w-])opacity\s*:\s*0(?:\.0+)?\s*(?:!\s*important\s*)?(?:;|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex UnseenStyle();

    [GeneratedRegex(@"(?:^|,)[\s,]*(?<url>[^\s,](?:\S*[^\s,])?)(?:[ \t\r\n]+(?<size>\d+(?:\.\d+)?)(?<unit>[wx]))?", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Candidates();

    /// <summary>The addresses of the pictures from outside the HTML shows, each once, in their order; tracking pixels are not among them. HTML that cannot be read in time gives none.</summary>
    public static IReadOnlyList<string> OutsideAddresses(string html)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try { Rewrite(html, address => { if (seen.Add(address)) found.Add(address); return null; }); }
        catch (RegexMatchTimeoutException) { return []; }
        return found;
    }

    /// <summary>Whether the HTML shows pictures that lie outside the mail.</summary>
    public static bool HasOutsidePictures(string html) => OutsideAddresses(html).Count > 0;

    /// <summary>
    /// The HTML with each fetched picture as a <c>data:</c> picture, in <c>img src</c> (the best of a <c>srcset</c>), <c>background=</c> and <c>url()</c> of styles; the <c>srcset</c> that would win over it is taken off.
    /// A picture that was not fetched stays as it is named and is not loaded. The whole never grows past <see cref="MaxWithOutside"/>.
    /// </summary>
    public static string WithOutsidePictures(string html, IReadOnlyDictionary<string, OutsidePicture?> fetched)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        long length = html.Length;
        try
        {
            return Rewrite(html, address =>
            {
                if (!fetched.TryGetValue(address, out var picture) || picture is null) return null;
                if (!data.TryGetValue(address, out var written)) data[address] = written = "data:" + picture.Type + ";base64," + Convert.ToBase64String(picture.Data);
                if (length + written.Length > MaxWithOutside) return null;
                length += written.Length;
                return written;
            });
        }
        catch (RegexMatchTimeoutException) { return html; }
    }

    private static string Rewrite(string html, Func<string, string?> picture) => Pieces().Replace(html, piece =>
    {
        if (piece.Groups["css"] is { Success: true } css)
        {
            var written = Css(css.Value, picture);
            return written == css.Value ? piece.Value : piece.Value[..(css.Index - piece.Index)] + written;
        }
        return piece.Groups["attrs"] is { Success: true } attributes ? Element(piece, attributes, picture) : piece.Value;
    });

    private static bool Outside(string address) =>
        address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("//", StringComparison.Ordinal);

    private static string Css(string css, Func<string, string?> picture) => CssUrl().Replace(css, m =>
    {
        var address = m.Groups["v"].Value.Trim();
        if (!Outside(address)) return m.Value;
        // only pictures: a style sheet or a font of the sender is not asked for
        var from = css.AsSpan(0, m.Index);
        var statement = from[(from.LastIndexOfAny(';', '{', '}') + 1)..].TrimStart();
        if (statement.StartsWith("@import", StringComparison.OrdinalIgnoreCase) || statement.StartsWith("src", StringComparison.OrdinalIgnoreCase)) return m.Value;
        return picture(address) is { } data ? "url('" + data + "')" : m.Value;
    });

    private static string Element(Match piece, Group attributes, Func<string, string?> picture)
    {
        var name = piece.Groups["name"].Value;
        var img = name.Equals("img", StringComparison.OrdinalIgnoreCase);
        var list = Attributes().Matches(attributes.Value).ToList();
        string? Of(string attribute) => list.FirstOrDefault(a => a.Groups["name"].Value.Equals(attribute, StringComparison.OrdinalIgnoreCase)) is { } a ? WebUtility.HtmlDecode(a.Groups["v"].Value).Trim() : null;

        // nothing of an element nobody sees is fetched; the size attributes only count for a picture itself
        if (Unseen(img ? Of("width") : null, img ? Of("height") : null, Of("style"), list.Any(a => a.Groups["name"].Value.Equals("hidden", StringComparison.OrdinalIgnoreCase)))) return piece.Value;

        // one value per attribute to write; an empty string takes the attribute off
        var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (img)
        {
            var set = Of("srcset");
            var best = set is null ? null : Best(set);
            var address = best ?? Of("src");
            if (address is not null && Outside(address) && picture(address) is { } data)
            {
                changes["src"] = data;
                if (set is not null) changes["srcset"] = "";
            }
        }
        else if (name.Equals("source", StringComparison.OrdinalIgnoreCase) && Of("srcset") is { } sources && Best(sources) is not null) changes["srcset"] = "";          // it would win over the picture's own src
        if (Of("background") is { } background && Outside(background) && picture(background) is { } behind) changes["background"] = behind;
        if (Of("style") is { } style && Css(style, picture) is var styled && styled != style) changes["style"] = styled;
        if (changes.Count == 0) return piece.Value;

        var tag = new StringBuilder("<").Append(name);
        foreach (var a in list)
        {
            var key = a.Groups["name"].Value;
            if (changes.TryGetValue(key, out var value))
            {
                if (value.Length > 0) { Append(tag, key, value); changes[key] = ""; }
            }
            else tag.Append(' ').Append(a.Value);
        }
        if (changes.TryGetValue("src", out var added) && added.Length > 0) Append(tag, "src", added);          // a picture named by its srcset alone
        return tag.Append(attributes.Value.TrimEnd().EndsWith('/') ? " />" : ">").ToString();

        static void Append(StringBuilder tag, string key, string value) =>
            tag.Append(' ').Append(key).Append("=\"").Append(value.Replace("&", "&amp;").Replace("\"", "&quot;")).Append('"');
    }

    /// <summary>A picture nobody sees, there to tell the sender that the mail was opened: at most 2 wide or high, or styled away. It is never fetched.</summary>
    private static bool Unseen(string? width, string? height, string? style, bool hidden)
    {
        static bool Tiny(string? size) => size is not null && double.TryParse(size.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? size[..^2] : size, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) && n <= 2;
        return hidden || Tiny(width) || Tiny(height) || (style is not null && UnseenStyle().IsMatch(style));
    }

    // the largest candidate of a srcset that lies outside
    private static string? Best(string set)
    {
        string? best = null;
        var size = -1.0;
        foreach (Match m in Candidates().Matches(set))
        {
            var address = m.Groups["url"].Value;
            if (!Outside(address)) continue;
            var n = m.Groups["size"].Success ? double.Parse(m.Groups["size"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
            if (n > size) (best, size) = (address, n);
        }
        return best;
    }
}
