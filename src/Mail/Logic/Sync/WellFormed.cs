namespace Mail.Sync;

/// <summary>
/// Text from a mail as the database can hold it. An emoji is two characters; a text cut between them, or broken by the sender, holds half of one, which no UTF-8 can write, and the zero character PostgreSQL refuses. One such mail stopped the sync of its whole
/// folder (2 Jan 2027), so nothing from outside is written without this.
/// </summary>
public static class WellFormed
{
    /// <summary>At most <paramref name="max"/> characters, never half an emoji, no zero character; a half one inside becomes the replacement character.</summary>
    public static string Of(string? text, int max = int.MaxValue)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length > max) text = text[..(max > 0 && char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
        if (text.Contains('\0')) text = text.Replace("\0", "");
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            return Mended(text);
        }
        return text;
    }

    private static string Mended(string text)
    {
        var into = new System.Text.StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes()) into.Append(rune);          // half an emoji is read as the replacement character
        return into.ToString();
    }
}
