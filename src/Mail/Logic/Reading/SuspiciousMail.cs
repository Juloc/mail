using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Compose;

namespace Mail.Reading;

/// <summary>
/// Whether a mail looks suspicious: it lies in spam, Gmail does not confirm its sender, its sender's name shows an address of another domain, or the text of a link names a domain that is neither
/// the link's nor the sender's. A mail the person sent is never one. In doubt it is. Only some of these hold its pictures back (<see cref="HoldsPictures"/>, DECISIONS 69).
/// </summary>
public static partial class SuspiciousMail
{
    private const int MaxLinks = 2000, MaxLinkText = 4000, MaxName = 1000;

    /// <summary>How long one page may look at the mails of a conversation; what is left when it is used up counts as suspicious.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(1);

    public static bool Is(string from, string? authentication, string? html, bool spam, bool own, CancellationToken ct = default, bool gmail = true) =>
        Reason(from, authentication, html, spam, own, ct, gmail) is not null;

    /// <summary>Whether a mail that is suspicious for this reason keeps its pictures back: spam, a sender Gmail calls forged, or a look that ran out of time.</summary>
    public static bool HoldsPictures(string? reason) => reason is "spam" or "sender" or "time";

    /// <summary>
    /// Why the mail is suspicious as one fixed word (spam, sender: Gmail says <c>dmarc=fail</c>, unconfirmed: Gmail does not confirm the sender, letters: its domain holds letters that pass for others, name, link, time), null when it is not. The word is safe for a log.
    /// Only at Gmail (<paramref name="gmail"/>) is anything known about the sender.
    /// </summary>
    public static string? Reason(string from, string? authentication, string? html, bool spam, bool own, CancellationToken ct = default, bool gmail = true)
    {
        if (own) return null;
        if (spam) return "spam";
        try
        {
            if (gmail && AuthenticationResults.Refused(authentication)) return "sender";
            var address = ComposeChecks.AddressOf(from);
            var at = address.LastIndexOf('@');
            var domain = at < 0 ? "" : address[(at + 1)..];
            if (gmail && (!domain.Contains('.') || !AuthenticationResults.Confirms(authentication, domain))) return "unconfirmed";
            ct.ThrowIfCancellationRequested();
            if (SenderAddress.RealForm(domain) is not null) return "letters";          // it may be confirmed and still pose as another
            return NamesAnother(from, domain) ? "name" : LinksElsewhere(html ?? "", domain, ct) ? "link" : null;
        }
        catch (RegexMatchTimeoutException) { return "time"; }
        catch (OperationCanceledException) { return "time"; }
    }

    [GeneratedRegex(@"[^\s@<>()\[\],;:""']+@([\p{L}\p{N}.-]+\.\p{L}{2,})", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Mailbox();

    // the name before the address: "PayPal service@example.org <x@example.com>"
    private static bool NamesAnother(string from, string domain)
    {
        var open = from.LastIndexOf('<');
        if (open < 0) return false;
        if (open > MaxName) return true;
        return Mailbox().Matches(Plain(from[..open])).Any(m => !Domains.Same(m.Groups[1].Value, domain));
    }

    // comments as a browser ends them, tags (no "<" in an unquoted part, so a row of unclosed tags costs one walk) and "<!...>"
    [GeneratedRegex(@"<!--(?:-?>|.*?(?:--!?>|$))|<(?<close>/)?(?<name>[a-z][a-z0-9:-]*)(?<attrs>(?:[\s/](?>(?:[^>""'<]+|""[^""]*""|'[^']*')*))?)>|<[!?][^<>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 500)]
    private static partial Regex Markup();

    // a tag inside a word does not part it (<b>bank</b>.example.org), a line or cell does
    private static readonly HashSet<string> Breaks = new(StringComparer.OrdinalIgnoreCase) { "br", "p", "div", "td", "th", "tr", "li", "table", "h1", "h2", "h3", "h4", "h5", "h6", "img" };

    // a reference a browser reads and the decoding here does not ("&period;", "&#46" without its semicolon)
    [GeneratedRegex(@"&(#|[a-zA-Z][a-zA-Z0-9]{1,31};)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Unread();

    // a domain written in words: with a scheme, or a name whose last part is letters; "@" before it (an address) counts too
    [GeneratedRegex(@"(?<![\p{L}\p{N}_.-])(?<host>(?:[\p{L}\p{N}-]{1,63}\.){1,8}\p{L}{2,24})(?![\p{L}\p{N}_-])", RegexOptions.CultureInvariant, 500)]
    private static partial Regex Named();

    // endings of files, not of domains
    private static readonly HashSet<string> FileEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "txt", "csv", "jpg", "jpeg", "png", "gif", "webp", "svg", "html", "htm", "php", "asp", "aspx", "js", "exe", "ics", "vcf",
    };

    // short endings a domain in words is taken for one also when written with a capital
    private static readonly HashSet<string> CommonEndings = new(StringComparer.OrdinalIgnoreCase) { "com", "net", "org", "de", "at", "ch", "eu", "uk" };

    // "ansehen.Hier": two words with a full stop and no space, told by the capital of the second; with "//" or "www." before it, it is meant as an address
    private static bool SentenceEnd(string text, Match named)
    {
        var host = named.Groups["host"].Value;
        var last = host[(host.LastIndexOf('.') + 1)..];
        return last.Length > 1 && char.IsUpper(last[0]) && last.Skip(1).All(char.IsLower) && !CommonEndings.Contains(last)
            && !host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && !text.AsSpan(0, named.Index).EndsWith("//");
    }

    private static readonly HashSet<string> Raw = new([.. MailShape.RawNames.Split('|'), "style"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Shown = new(["textarea", "xmp"], StringComparer.OrdinalIgnoreCase);

    private static int EndOf(string html, string name, int from)
    {
        var close = "</" + name;
        for (var at = html.IndexOf(close, from, StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf(close, at + close.Length, StringComparison.OrdinalIgnoreCase))
            if (at + close.Length >= html.Length || html[at + close.Length] is '>' or '/' || char.IsWhiteSpace(html[at + close.Length])) return at;
        return html.Length;
    }

    // a "=" that belongs to no name: a browser makes it part of a name, and the attributes after it may then be read otherwise here than there
    private static bool StrayEquals(string attributes)
    {
        var at = 0;
        foreach (Match a in MailShape.Attributes().Matches(attributes))
        {
            if (attributes.AsSpan(at, a.Index - at).Contains('=')) return true;
            at = a.Index + a.Length;
        }
        return attributes.AsSpan(at).Contains('=');
    }

    private sealed class OpenLink(string attributes)
    {
        public string Attributes { get; } = attributes;
        public StringBuilder Text { get; } = new();

        // false: longer than a link's words are
        public bool Add(ReadOnlySpan<char> words)
        {
            foreach (var c in words)
            {
                if (!char.IsWhiteSpace(c)) Text.Append(c);
                else if (Text.Length > 0 && Text[^1] != ' ') Text.Append(' ');
                if (Text.Length > MaxLinkText) return false;
            }
            return true;
        }
    }

    private static bool LinksElsewhere(string html, string sender, CancellationToken ct)
    {
        var links = 0;
        var at = 0;
        OpenLink? link = null;
        var next = 0;
        var foreign = false;          // after an open <svg> or <math> a browser reads the content of these names as tags, not as text
        while (Markup().Match(html, next) is { Success: true } m)
        {
            ct.ThrowIfCancellationRequested();
            if (Unclosed(html.AsSpan(at, m.Index - at), link is not null) || (link is not null && !link.Add(html.AsSpan(at, m.Index - at)))) return true;
            at = next = m.Index + m.Length;
            var name = m.Groups["name"].Value;
            if (StrayEquals(m.Groups["attrs"].Value)) return true;
            if (!m.Groups["close"].Success && (name.Equals("svg", StringComparison.OrdinalIgnoreCase) || name.Equals("math", StringComparison.OrdinalIgnoreCase)) && !SelfClosed(m.Groups["attrs"].Value)) foreign = true;
            if (!m.Groups["close"].Success && Raw.Contains(name))
            {
                if (foreign) return true;          // what stands in there may be a link: in doubt, suspicious (never counted back: a "</svg>" may be ignored by a browser)
                // text up to the end tag, as a browser reads it: what looks like a tag or a comment in there is none
                var end = EndOf(html, name, at);
                if (link is not null && Shown.Contains(name) && !link.Add(html.AsSpan(at, end - at))) return true;
                at = next = end;
                continue;
            }
            if (name.Equals("a", StringComparison.OrdinalIgnoreCase))
            {
                if (link is not null && Lies(link, sender)) return true;
                link = null;
                if (m.Groups["close"].Success) continue;
                if (++links > MaxLinks) return true;
                link = new OpenLink(m.Groups["attrs"].Value);
            }
            else if (link is not null && Breaks.Contains(name) && !link.Add(" ")) return true;
        }
        if (Unclosed(html.AsSpan(at), link is not null) || (link is not null && !link.Add(html.AsSpan(at)))) return true;
        return link is not null && Lies(link, sender);
    }

    // "<svg />": the only way such an element is closed at once ("a=b/" is a value)
    private static bool SelfClosed(string attributes) => attributes.EndsWith('/') && (attributes.Length == 1 || attributes[^2] is '"' or '\'' || char.IsWhiteSpace(attributes[^2]));

    // markup that was not read as such: a browser may still make something of it, a link or, inside one, a tag that parts nothing
    private static bool Unclosed(ReadOnlySpan<char> words, bool inLink)
    {
        for (var i = words.IndexOf('<'); i >= 0 && i + 1 < words.Length;)
        {
            var next = words[i + 1];
            if (inLink && (char.IsAsciiLetter(next) || next is '/' or '!' or '?')) return true;
            if (next is 'a' or 'A' && i + 2 < words.Length && (char.IsWhiteSpace(words[i + 2]) || words[i + 2] == '/')) return true;
            var more = words[(i + 1)..].IndexOf('<');
            i = more < 0 ? -1 : i + 1 + more;
        }
        return false;
    }

    private static bool Lies(OpenLink link, string sender)
    {
        var decoded = WebUtility.HtmlDecode(link.Text.ToString());
        if (Unread().IsMatch(decoded)) return true;
        var words = Plain(decoded);
        string? target = null;
        var mailto = false;
        var looked = false;
        foreach (Match named in Named().Matches(words))
        {
            var host = named.Groups["host"].Value;
            if (FileEndings.Contains(host[(host.LastIndexOf('.') + 1)..]) || SentenceEnd(words, named) || Domains.Same(host, sender)) continue;
            if (!looked) { (target, mailto) = TargetOf(link.Attributes); looked = true; }
            // the domain of a mail address in the words says who is written to, not where a web link leads (a person's own address in a notice)
            if (!mailto && target is not null && named.Index > 0 && words[named.Index - 1] == '@') continue;
            if (target is null || !Domains.Same(host, target)) return true;
        }
        return false;
    }

    // the first href, read as the attributes are read: "href=" inside another attribute's value is not one
    private static (string? Host, bool Mailto) TargetOf(string attributes)
    {
        if (MailShape.Attributes().Matches(attributes).FirstOrDefault(a => a.Groups["name"].Value.Equals("href", StringComparison.OrdinalIgnoreCase)) is not { } found) return (null, false);
        var href = WebUtility.HtmlDecode(found.Groups["v"].Value).Trim();
        if (href.StartsWith("//", StringComparison.Ordinal)) href = "https:" + href;
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return (null, false);
        if (uri.Scheme == Uri.UriSchemeMailto) return (href[(href.IndexOf('@') + 1)..].Split('?', '&', ',')[0], true);
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? uri.IdnHost : null, false);
    }

    // as a person reads it: full-width and other look-alikes folded, invisible marks gone
    private static string Plain(string text)
    {
        try { text = text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { /* a broken character: as it is */ }
        return new string([.. text.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
    }
}

/// <summary>A time that several looks share. A look that cannot end within what is left, or has nothing left, is not one.</summary>
public sealed class LookBudget(TimeSpan time)
{
    private TimeSpan _left = time;

    public bool Run(Action<CancellationToken> look)
    {
        if (_left <= TimeSpan.Zero) return false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var limit = new CancellationTokenSource(_left);
        var whole = false;
        try
        {
            look(limit.Token);
            return whole = !limit.IsCancellationRequested;
        }
        catch (OperationCanceledException) { return false; }
        // a timer may fire a little before the watch says so: a look that was cut off leaves nothing
        finally { _left = whole ? _left - watch.Elapsed : TimeSpan.Zero; }
    }
}
