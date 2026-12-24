using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Compose;

namespace Mail.Reading;

/// <summary>
/// Whether a mail is one whose pictures are not fetched by themselves: it lies in spam, Gmail does not confirm its sender, its sender's name shows an address of another domain, or the text of a link names a domain that is neither
/// the link's nor the sender's. A mail the person sent is never one. In doubt it is.
/// </summary>
public static partial class SuspiciousMail
{
    private const int MaxLinks = 2000, MaxLinkText = 1000;

    public static bool Is(string from, string? authentication, string? html, bool spam, bool own)
    {
        if (own) return false;
        if (spam) return true;
        try
        {
            var address = ComposeChecks.AddressOf(from);
            var at = address.LastIndexOf('@');
            var domain = at < 0 ? "" : address[(at + 1)..];
            if (Domains.Site(domain).Length == 0 || !AuthenticationResults.Confirms(authentication, domain)) return true;
            return NamesAnother(from, domain) || LinksElsewhere(html ?? "", domain);
        }
        catch (RegexMatchTimeoutException) { return true; }
    }

    [GeneratedRegex(@"[^\s@<>()\[\],;:""']+@([\p{L}\p{N}.-]+\.\p{L}{2,})", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Mailbox();

    // the name before the address: "PayPal service@example.org <x@example.com>"
    private static bool NamesAnother(string from, string domain)
    {
        var open = from.LastIndexOf('<');
        if (open < 0) return false;
        return Mailbox().Matches(Plain(from[..open])).Any(m => !Domains.Same(m.Groups[1].Value, domain));
    }

    [GeneratedRegex(@"<!--.*?(-->|$)", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Comments();

    [GeneratedRegex(@"<a(?<tag>(?:[\s/](?:[^>""']|""[^""]*""|'[^']*')*)?)>(?<text>.*?)(?=</a[\s>]|<a[\s/>]|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Link();

    [GeneratedRegex(@"<(?:[^>""']|""[^""]*""|'[^']*')*>", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Tags();

    [GeneratedRegex(@"^</?(br|p|div|td|th|tr|li|table|h[1-6]|img)(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Breaks();

    // a domain written in words: with a scheme, or a name whose last part is letters; "@" before it (an address) counts too
    [GeneratedRegex(@"(?<![\p{L}\p{N}_.-])(?<host>(?:[\p{L}\p{N}-]{1,63}\.){1,8}\p{L}{2,24})(?![\p{L}\p{N}_-])", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Named();

    // endings of files, not of domains
    private static readonly HashSet<string> FileEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "txt", "csv", "jpg", "jpeg", "png", "gif", "webp", "svg", "html", "htm", "php", "asp", "aspx", "js", "exe", "ics", "vcf",
    };

    private static bool LinksElsewhere(string html, string sender)
    {
        var links = 0;
        foreach (Match link in Link().Matches(Comments().Replace(html, "")))
        {
            if (++links > MaxLinks) return true;
            // a tag inside a word does not part it (<b>bank</b>.example.org), a line or cell does
            var inner = Tags().Replace(link.Groups["text"].Value, static t => Breaks().IsMatch(t.Value) ? " " : "");
            if (inner.Length > MaxLinkText * 4) inner = inner[..(MaxLinkText * 4)];
            var text = Plain(WebUtility.HtmlDecode(inner));
            string? target = null;
            var looked = false;
            foreach (Match named in Named().Matches(text))
            {
                var host = named.Groups["host"].Value;
                if (FileEndings.Contains(host[(host.LastIndexOf('.') + 1)..]) || Domains.Same(host, sender)) continue;
                if (!looked) { target = TargetOf(link.Groups["tag"].Value); looked = true; }
                if (target is null || !Domains.Same(host, target)) return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"(?<![\w-])href\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s""'>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Href();

    private static string? TargetOf(string tag)
    {
        if (Href().Match(tag) is not { Success: true } m) return null;
        var href = WebUtility.HtmlDecode(m.Groups["v"].Value).Trim();
        if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme == Uri.UriSchemeMailto) return href[(href.IndexOf('@') + 1)..].Split('?', '&', ',')[0];
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? uri.IdnHost : null;
    }

    // as a person reads it: full-width and other look-alikes folded, invisible marks gone
    private static string Plain(string text)
    {
        try { text = text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { /* a broken character: as it is */ }
        return new string([.. text.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
    }
}
