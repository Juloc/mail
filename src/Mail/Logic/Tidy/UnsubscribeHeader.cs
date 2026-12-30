using System.Text.RegularExpressions;
using Mail.Reading;

namespace Mail.Tidy;

/// <summary>The mail a <c>mailto:</c> way asks for.</summary>
public sealed record UnsubscribeMail(string To, string Subject, string Text);

/// <summary>The ways a mail offers out of its list (RFC 2369, RFC 8058): an https address, whether it takes one click (only with a good signature of the sender's own domain), and a mail. Both may be null.</summary>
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

    public static UnsubscribeWays Read(string? unsubscribe, string? post, string? authentication, string sender)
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
        var oneClick = link is not null && AuthenticationResults.Signed(authentication) && AuthenticationResults.Confirms(authentication, sender[(sender.LastIndexOf('@') + 1)..]) && string.Equals((post ?? "").Trim(), "List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase);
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
