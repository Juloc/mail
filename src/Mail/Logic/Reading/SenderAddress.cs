using System.Globalization;
using Mail.Compose;

namespace Mail.Reading;

/// <summary>What an opened mail says about its sender's address (DECISIONS 75): whether it is proven and whether it only looks like a known one.</summary>
public static class SenderAddress
{
    private static readonly System.Buffers.SearchValues<char> Ordinary = System.Buffers.SearchValues.Create([.. Enumerable.Range(0, 128).Select(c => (char)c), .. "äöüßàâáãåæçèéêëìíîïñòóôõøœùúûýÿÄÖÜÀÂÁÃÅÆÇÈÉÊËÌÍÎÏÑÒÓÔÕØŒÙÚÛÝ"]);

    /// <summary>The domain of the address in a From line, as written; empty without one.</summary>
    public static string DomainOf(string from)
    {
        var address = ComposeChecks.AddressOf(from);
        var at = address.LastIndexOf('@');
        return at < 0 ? "" : address[(at + 1)..];
    }

    /// <summary>How the sender is proven. Only Gmail says it; nothing is said about a mail the person sent.</summary>
    public static SenderProof ProofOf(string from, string? authentication, bool own, bool gmail)
    {
        if (own) return SenderProof.None;
        if (!gmail) return SenderProof.Unknown;
        if (AuthenticationResults.Refused(authentication)) return SenderProof.Forged;
        var domain = DomainOf(from);
        return domain.Contains('.') && AuthenticationResults.Confirms(authentication, domain) ? SenderProof.Confirmed : SenderProof.Unconfirmed;
    }

    /// <summary>
    /// The real ASCII form (<c>xn--...</c>) of a domain that holds letters which may pass for normal ones (Cyrillic, Greek, a dotless i, ...); null for any other domain, empty when it has no such form.
    /// Umlauts and letters with a clear accent are ordinary in a domain and look like nothing else.
    /// </summary>
    public static string? RealForm(string domain)
    {
        if (!domain.AsSpan().ContainsAnyExcept(Ordinary)) return null;
        try { return new IdnMapping().GetAscii(domain).ToLowerInvariant(); }
        catch (ArgumentException) { return ""; }
    }
}
