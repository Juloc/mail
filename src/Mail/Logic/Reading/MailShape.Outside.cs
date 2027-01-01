using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Base.Web.Net;

namespace Mail.Reading;

// The pictures from outside that a mail's HTML shows, and the HTML with the fetched ones put in as data: pictures (DECISIONS 61). What this does not see is simply not loaded: the frame's policy lets only data: through.
public static partial class MailShape
{
    /// <summary>How long the HTML with its outside pictures inside may get, in characters: the 6 MB of pictures of one mail as base64 and the mail around them.</summary>
    public const int MaxWithOutside = 10 * 1024 * 1024;

    /// <summary>An HTML of more characters than this (its own, without what stands in it as base64) is not searched for pictures.</summary>
    public const int MaxSearched = 1024 * 1024;

    /// <summary>How many <c>url()</c> and elements that could show a picture are looked at in one mail.</summary>
    public const int MaxLooked = 2000;

    // no "<" in an unquoted part of a tag: a row of tags that are never closed is then left behind one after the other, not searched again and again
    private const string Inside = @"(?:[\s/](?>(?:[^>""'<]+|""[^""]*""|'[^']*')*))?";          // atomic: a tag that does not end is walked once

    /// <summary>The elements whose content a browser takes as text up to their end tag: no tag and no comment begins inside.</summary>
    internal const string RawNames = "title|textarea|xmp|noembed|noframes|iframe|script";

    [GeneratedRegex(@"<!--(?:-?>|.*?(?:--!?>|$))|<(?<raw>" + RawNames + @")(?![^\s/>])" + Inside + @">.*?(?=</\k<raw>[\s/>]|$)|<style(?<styletag>" + Inside + @")>(?<css>.*?)(?=</style|$)|<(?<name>[a-z][a-z0-9:-]*)(?<attrs>" + Inside + @")>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 500)]
    private static partial Regex Pieces();

    [GeneratedRegex(@"(?<name>[^\s""'/=<>]+)(?:\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s""'>]+)))?", RegexOptions.CultureInvariant, 500)]
    internal static partial Regex Attributes();

    [GeneratedRegex(@"url\(\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^""'()\s]+))\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"background\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex BackgroundAttribute();

    /// <summary>What one search may still look at.</summary>
    private sealed class Looked(CancellationToken ct)
    {
        private int _count;

        public bool Next()
        {
            ct.ThrowIfCancellationRequested();
            return ++_count <= MaxLooked;
        }
    }

    // the mail's own characters: a picture that stands in it as base64 has nothing to search
    private static bool Searchable(string html)
    {
        var own = html.Length;
        for (var at = html.IndexOf(";base64,", StringComparison.Ordinal); at >= 0 && own > MaxSearched;)
        {
            var end = at + 8;
            while (end < html.Length && (char.IsAsciiLetterOrDigit(html[end]) || html[end] is '+' or '/' or '=')) end++;
            own -= end - at - 8;
            at = html.IndexOf(";base64,", end, StringComparison.Ordinal);
        }
        return own <= MaxSearched;
    }

    /// <summary>The addresses of the pictures from outside the HTML shows, each once, in their order; tracking pixels are not among them. HTML that cannot be read in time gives none.</summary>
    public static IReadOnlyList<string> OutsideAddresses(string html, CancellationToken ct = default)
    {
        if (!Searchable(html)) return [];
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try { Rewrite(html, address => { if (seen.Add(address)) found.Add(address); return null; }, ct); }
        catch (RegexMatchTimeoutException) { return []; }
        return found;
    }

    /// <summary>Whether the HTML shows pictures that lie outside the mail.</summary>
    public static bool HasOutsidePictures(string html, CancellationToken ct = default) => OutsideAddresses(html, ct).Count > 0;

    /// <summary>
    /// The HTML with each fetched picture as a <c>data:</c> picture, in <c>img src</c> (the best of a <c>srcset</c>), <c>background=</c> and <c>url()</c> of styles; the <c>srcset</c> that would win over it is taken off.
    /// A picture that was not fetched stays as it is named and is not loaded. Each is put in at most twice (one mail may name it thousands of times) and the whole never grows past <see cref="MaxWithOutside"/>.
    /// </summary>
    /// <param name="put">What stands for a picture in the text; default its <c>data:</c> address. The limits count the <c>data:</c> address either way.</param>
    public static string WithOutsidePictures(string html, IReadOnlyDictionary<string, OutsidePicture?> fetched, CancellationToken ct = default, Func<OutsidePicture, string>? put = null, long already = 0)
    {
        if (!Searchable(html)) return html;
        // written before the search: turning megabytes into text is no time of the regex, which would give up and leave every picture out
        var data = new Dictionary<string, (string Text, long Length, int Uses)>(StringComparer.Ordinal);
        foreach (var (address, picture) in fetched)
            if (picture is not null) data[address] = (put?.Invoke(picture) ?? "data:" + picture.Type + ";base64," + Convert.ToBase64String(picture.Data), 7 + DataLength(picture.Type, picture.Data.Length), 0);
        long length = html.Length + already;          // what the mail's own pictures will take in the answer
        try
        {
            return Rewrite(html, address =>
            {
                if (!data.TryGetValue(address, out var known)) return null;
                var (written, size, uses) = known;
                if (uses >= MaxUses || length + size > MaxWithOutside) return null;
                data[address] = (written, size, uses + 1);
                length += size;
                return written;
            }, ct);
        }
        catch (RegexMatchTimeoutException) { return html; }
    }

    private static string Rewrite(string html, Func<string, string?> picture, CancellationToken ct)
    {
        var looked = new Looked(ct);
        return Pieces().Replace(html, piece =>
        {
            ct.ThrowIfCancellationRequested();
            if (piece.Groups["css"] is { Success: true } css)
            {
                var written = Css(css.Value, looked, picture);
                return written == css.Value ? piece.Value : piece.Value[..(css.Index - piece.Index)] + written;
            }
            if (piece.Groups["attrs"] is not { Success: true, Length: > 0 } attributes) return piece.Value;
            // only what could show a picture counts against the limit: a newsletter styles thousands of cells before its last picture
            var text = attributes.Value;
            var name = piece.Groups["name"].ValueSpan;
            var may = name.Equals("img", StringComparison.OrdinalIgnoreCase) || name.Equals("source", StringComparison.OrdinalIgnoreCase)
                ? text.Contains("src", StringComparison.OrdinalIgnoreCase) || text.Contains("background", StringComparison.OrdinalIgnoreCase) || text.Contains("style", StringComparison.OrdinalIgnoreCase)
                : text.Contains("url(", StringComparison.OrdinalIgnoreCase) || (text.Contains("background", StringComparison.OrdinalIgnoreCase) && BackgroundAttribute().IsMatch(text));
            return may && looked.Next() ? Element(piece, attributes, looked, picture) : piece.Value;
        });
    }

    private static bool Outside(string address) =>
        address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("//", StringComparison.Ordinal);

    // one walk forward through the style: it remembers where the statement began that the url() stands in, so no url() looks back over the whole
    private static string Css(string css, Looked looked, Func<string, string?> picture)
    {
        int walked = 0, statement = -1;
        return CssUrl().Replace(css, m =>
        {
            for (; walked < m.Index; walked++)
                if (css[walked] is ';' or '{' or '}') statement = -1;
                else if (statement < 0 && !char.IsWhiteSpace(css[walked])) statement = walked;
            if (!looked.Next()) return m.Value;
            var address = m.Groups["v"].Value.Trim();
            if (!Outside(address)) return m.Value;
            // only pictures: a style sheet or a font of the sender is not asked for
            var from = statement < 0 ? [] : css.AsSpan(statement, m.Index - statement);
            if (from.StartsWith("@import", StringComparison.OrdinalIgnoreCase) || from.StartsWith("src", StringComparison.OrdinalIgnoreCase)) return m.Value;
            return picture(address) is { } data ? "url('" + data + "')" : m.Value;
        });
    }

    private static string Element(Match piece, Group attributes, Looked looked, Func<string, string?> picture)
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
        if (Of("style") is { } style && Css(style, looked, picture) is var styled && styled != style) changes["style"] = styled;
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
    private static bool Unseen(string? width, string? height, string? style, bool hidden) => hidden || Tiny(width) || Tiny(height) || (style is not null && UnseenStyle(style));

    private static bool Tiny(string? size) => size is not null && double.TryParse(size.EndsWith("px", StringComparison.OrdinalIgnoreCase) || size.EndsWith("pt", StringComparison.OrdinalIgnoreCase) ? size[..^2] : size,
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) && n <= 2;

    // declaration by declaration, in one walk
    private static bool UnseenStyle(string style)
    {
        foreach (var declaration in style.Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0) continue;
            var name = declaration[..colon].Trim().ToLowerInvariant();
            var value = declaration[(colon + 1)..];
            if (value.IndexOf('!') is var bang and >= 0) value = value[..bang];
            value = value.Trim().ToLowerInvariant();
            if (name is "width" or "height" ? Tiny(value) : name == "display" ? value == "none" : name == "visibility" ? value == "hidden" : name == "opacity" && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var o) && o == 0) return true;
        }
        return false;
    }

    // the largest candidate of a srcset that lies outside: address, then "2x" or "600w", candidates apart by commas
    private static string? Best(string set)
    {
        string? best = null;
        var size = -1.0;
        for (var i = 0; i < set.Length;)
        {
            while (i < set.Length && (char.IsWhiteSpace(set[i]) || set[i] == ',')) i++;
            var start = i;
            while (i < set.Length && !char.IsWhiteSpace(set[i])) i++;
            var address = set[start..i];
            var n = 1.0;
            if (address.EndsWith(',')) address = address.TrimEnd(',');
            else
            {
                var from = i;
                while (i < set.Length && set[i] != ',') i++;
                var descriptor = set.AsSpan(from, i - from).Trim();
                if (descriptor is [.. var number, 'w' or 'x'] && double.TryParse(number, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var said)) n = said;
            }
            if (Outside(address) && n > size) (best, size) = (address, n);
        }
        return best;
    }
}
