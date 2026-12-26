namespace Mail.Inbox;

/// <summary>
/// Where the reading pane stands, the person's own choice: <c>right</c> (the default), <c>below</c> or <c>off</c>. It is a setting of the person (<see cref="Key"/>, OPS-03); the lists read it in their own trip and the link of the
/// view switch carries it as <c>pane=</c>. Anything else is no choice.
/// </summary>
public static class Arrangement
{
    public const string Key = "mail.pane", Param = "pane", Right = "right", Below = "below", Off = "off";

    public static readonly string[] All = [Right, Below, Off];

    public static bool Known(string? value) => value is Right or Below or Off;

    /// <summary>What a stored or asked word means: itself when it is one of the three, else the default.</summary>
    public static string Of(string? value) => Known(value) ? value! : Right;

    /// <summary>
    /// Whether a request may change the setting: not when the browser only loads ahead, and not when another site sends it (<c>Sec-Fetch-Site</c>; a browser that says nothing is an old one, whose session cookie is not sent across
    /// sites anyway).
    /// </summary>
    public static bool MayStore(string? secPurpose, string? purpose, string? fetchSite) =>
        !(secPurpose ?? "").Contains("prefetch", StringComparison.OrdinalIgnoreCase) && !string.Equals(purpose, "prefetch", StringComparison.OrdinalIgnoreCase) && fetchSite is null or "" or "same-origin" or "none";
}
