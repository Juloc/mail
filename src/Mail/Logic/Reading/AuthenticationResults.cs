using System.Text.RegularExpressions;

namespace Mail.Reading;

/// <summary>
/// Reads the topmost <c>Authentication-Results</c> header of a mail, which counts only when Gmail wrote it itself (a sender can write any such header further down). What stands in comments or quotes does not count.
/// </summary>
public static partial class AuthenticationResults
{
    /// <summary>The name under which Gmail signs what it found when a mail came in.</summary>
    public const string Server = "mx.google.com";

    [GeneratedRegex(@"\([^()]*\)", RegexOptions.None, 200)]
    private static partial Regex Comment();

    [GeneratedRegex("\"(\\\\.|[^\"\\\\])*\"", RegexOptions.None, 200)]
    private static partial Regex Quoted();

    private const int MaxLength = 8000;

    // the results, each as its words: "dkim=pass", "header.i=@example.com", ...
    private static string[][] Results(string? header)
    {
        if (header is null || header.Length > MaxLength) return [];
        var text = Quoted().Replace(header, "\"\"");
        for (var before = ""; before != text;) (before, text) = (text, Comment().Replace(text, " "));          // comments may lie in comments
        var parts = text.Split(';', StringSplitOptions.TrimEntries);
        var server = parts[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (server.Length == 0 || !server[0].Equals(Server, StringComparison.OrdinalIgnoreCase)) return [];
        return [.. parts.Skip(1).Select(p => p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 0)];
    }

    /// <summary>Whether Gmail says the mail's DKIM signature holds.</summary>
    public static bool Signed(string? header)
    {
        try { return Results(header).Any(r => Is(r[0], "dkim=pass")); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Whether Gmail says the mail really comes from <paramref name="domain"/> (the domain of the From address): <c>dmarc=pass</c> for it, else a signature that holds (<c>dkim=pass</c>) of the sender's own domain.</summary>
    public static bool Confirms(string? header, string domain)
    {
        if (domain.Length == 0) return false;
        try
        {
            foreach (var r in Results(header))
            {
                if (Is(r[0], "dmarc=pass") && Value(r, "header.from") is var from && (from is null || Domains.Same(from, domain))) return true;
                if (Is(r[0], "dkim=pass") && (Value(r, "header.i") ?? Value(r, "header.d")) is { } signer && Domains.Same(signer[(signer.LastIndexOf('@') + 1)..], domain)) return true;
            }
            return false;
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool Is(string word, string result) => word.Equals(result, StringComparison.OrdinalIgnoreCase);

    private static string? Value(string[] words, string name) =>
        words.FirstOrDefault(w => w.Length > name.Length && w[name.Length] == '=' && w.StartsWith(name, StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..];
}

/// <summary>When two host names belong to the same owner, as far as a name says it.</summary>
public static class Domains
{
    private static readonly HashSet<string> Registries = new(StringComparer.OrdinalIgnoreCase) { "co", "com", "net", "org", "ac", "gov", "edu", "or", "ne", "gv" };

    /// <summary>The domain somebody registered: the last two parts, three under a country's <c>co.</c>, <c>com.</c> and the like. Empty for a name without a dot.</summary>
    public static string Site(string host)
    {
        var labels = host.Trim().TrimEnd('.').ToLowerInvariant().Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length == 0)) return "";
        var keep = labels.Length > 2 && labels[^1].Length == 2 && Registries.Contains(labels[^2]) ? 3 : 2;
        return string.Join('.', labels[^keep..]);
    }

    /// <summary>Whether both lie in the same registered domain (international names compared as punycode).</summary>
    public static bool Same(string a, string b) => Ascii(a) is { Length: > 0 } x && x == Ascii(b);

    private static string Ascii(string host)
    {
        try { return Site(new System.Globalization.IdnMapping().GetAscii(host.Trim().TrimEnd('.'))); }
        catch (ArgumentException) { return ""; }
    }
}
