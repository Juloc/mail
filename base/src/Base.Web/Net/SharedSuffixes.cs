namespace Base.Web.Net;

/// <summary>
/// Under which names different people register their own names, and when two host names belong to one owner as far as a name says it. The ONE list of the family (no public suffix list: the common ones).
/// </summary>
public static class SharedSuffixes
{
    // second labels under a two-letter country domain: example.co.uk, example.com.au
    private static readonly HashSet<string> Registries = new(StringComparer.Ordinal) { "co", "com", "net", "org", "ac", "gov", "edu", "or", "ne", "gv" };

    private static readonly HashSet<string> Suffixes = new(StringComparer.Ordinal)
    {
        "uk", "co.uk", "me.uk", "org.uk", "ltd.uk", "plc.uk", "net.uk", "sch.uk", "ac.uk", "gov.uk", "nhs.uk",
        "onmicrosoft.com", "github.io", "gitlab.io", "web.app", "firebaseapp.com", "pages.dev", "workers.dev", "herokuapp.com", "azurewebsites.net", "cloudfront.net", "amazonaws.com", "blogspot.com",
        "netlify.app", "vercel.app", "appspot.com", "windows.net", "duckdns.org",
    };

    /// <summary>Whether the name itself is one under which others register: it is nobody's own.</summary>
    public static bool IsSuffix(string host)
    {
        var labels = host.Split('.');
        return Suffixes.Contains(host) || (labels.Length == 2 && labels[1].Length == 2 && Registries.Contains(labels[0]));
    }

    // whether the name lies under such a suffix (or is one)
    private static bool Shared(string host)
    {
        for (var at = 0; at >= 0; at = host.IndexOf('.', at) is var dot and >= 0 ? dot + 1 : -1)
            if (IsSuffix(host[at..])) return true;
        return false;
    }

    /// <summary>
    /// Whether two host names (lower case, punycode, no closing dot) have one owner: the same registered domain (the last two parts); under a shared suffix only the same name, or one below the other. A name without a
    /// dot and a bare suffix belong to nobody.
    /// </summary>
    public static bool SameOwner(string a, string b)
    {
        if (!a.Contains('.') || !b.Contains('.') || IsSuffix(a) || IsSuffix(b)) return false;
        if (a == b) return true;
        if (Shared(a) || Shared(b)) return a.EndsWith("." + b, StringComparison.Ordinal) || b.EndsWith("." + a, StringComparison.Ordinal);
        return LastTwo(a) == LastTwo(b);

        static string LastTwo(string host) => string.Join('.', host.Split('.')[^2..]);
    }
}
