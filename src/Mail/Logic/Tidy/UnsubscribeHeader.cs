using System.Text.RegularExpressions;

namespace Mail.Tidy;

/// <summary>The mail a <c>mailto:</c> way asks for.</summary>
public sealed record UnsubscribeMail(string To, string Subject, string Text);

/// <summary>The ways a mail offers out of its list (RFC 2369, RFC 8058): an https address, whether it takes one click (only with a signature the server found good), and a mail. Both may be null.</summary>
public sealed record UnsubscribeWays(Uri? Link, bool OneClick, UnsubscribeMail? Mail)
{
    public bool Any => Link is not null || Mail is not null;
}

/// <summary>
/// Reads <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c> of a stranger's mail. Only what is safe to act on is taken: an https address without a user name (http travels in clear and is left out) and a mail to ONE plain
/// address; its subject and text are one line each and short, and no other field of the address (cc, bcc, more recipients) is read.
/// </summary>
public static partial class UnsubscribeHeader
{
    private const int MaxLink = 2000, MaxSubject = 200, MaxText = 500;

    [GeneratedRegex("<([^<>]*)>")]
    private static partial Regex Entry();

    [GeneratedRegex(@"^[^\s@<>,;:""'\\()\[\]]+@[^\s@<>,;:""'\\()\[\]]+\.[^\s@<>,;:""'\\()\[\]]+$")]
    private static partial Regex Address();

    /// <summary>The name under which Gmail signs what it found when a mail came in.</summary>
    public const string Server = "mx.google.com";

    [GeneratedRegex(@"\([^()]*\)")]
    private static partial Regex Comment();

    [GeneratedRegex("\"(\\\\.|[^\"\\\\])*\"")]
    private static partial Regex Quoted();

    /// <summary>
    /// Whether the receiving server says the mail's DKIM signature holds (RFC 8058 wants the signature checked before one click): the topmost Authentication-Results header must be Gmail's own and say <c>dkim=pass</c>. What stands in
    /// comments or quotes does not count.
    /// </summary>
    public static bool Signed(string? authentication)
    {
        var text = Quoted().Replace(authentication ?? "", "\"\"");
        for (var before = ""; before != text;) (before, text) = (text, Comment().Replace(text, " "));          // comments may lie in comments
        var parts = text.Split(';', StringSplitOptions.TrimEntries);
        var server = parts[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return server.Length > 0 && server[0].Equals(Server, StringComparison.OrdinalIgnoreCase)
            && parts.Skip(1).Any(p => p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var first, ..] && first.Equals("dkim=pass", StringComparison.OrdinalIgnoreCase));
    }

    public static UnsubscribeWays Read(string? unsubscribe, string? post, string? authentication)
    {
        Uri? link = null;
        UnsubscribeMail? mail = null;
        foreach (Match m in Entry().Matches(unsubscribe ?? ""))
        {
            var text = string.Concat(m.Groups[1].Value.Where(c => !char.IsWhiteSpace(c)));          // a long address is folded over lines
            if (text.Length > MaxLink) continue;
            if (link is null && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0) link = uri;
            else if (mail is null && text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) mail = MailOf(text["mailto:".Length..]);
        }
        var oneClick = link is not null && Signed(authentication) && string.Equals((post ?? "").Trim(), "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase);
        return new UnsubscribeWays(link, oneClick, mail);
    }

    private static UnsubscribeMail? MailOf(string rest)
    {
        var cut = rest.IndexOf('?');
        var to = Uri.UnescapeDataString(cut < 0 ? rest : rest[..cut]);
        if (to.Length > 320 || !Address().IsMatch(to)) return null;
        string subject = "unsubscribe", text = "unsubscribe";
        foreach (var field in cut < 0 ? [] : rest[(cut + 1)..].Split('&'))
        {
            var at = field.IndexOf('=');
            if (at < 0) continue;
            var value = Line(Uri.UnescapeDataString(field[(at + 1)..]));
            if (value.Length == 0) continue;
            if (field[..at].Equals("subject", StringComparison.OrdinalIgnoreCase)) subject = value.Length > MaxSubject ? value[..MaxSubject] : value;
            else if (field[..at].Equals("body", StringComparison.OrdinalIgnoreCase)) text = value.Length > MaxText ? value[..MaxText] : value;
        }
        return new UnsubscribeMail(to, subject, text);
    }

    private static string Line(string s) => new string([.. s.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
}
