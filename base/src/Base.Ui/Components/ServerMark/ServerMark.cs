using System.Globalization;
using System.Text;

namespace Base.Ui;

/// <summary>
/// The mark of a machine or another thing a person keeps several of (decision 963): a square in one of the ten category colours with a short label and, in its corner, a sign (an icon of the sprite). What the person chose wins; else the
/// colour is made from a stable key (an id) and the label from the name. <c>ServerMark.js</c> draws the same mark in the browser; both are checked against <c>tests/Base.Tests/js/server-mark-examples.json</c>. The label is drawn by the
/// stylesheet from <c>data-l</c>, so it is never part of the text of a link or a row; the mark is decoration (the name stands beside it).
/// </summary>
public sealed class ServerMark(string key, string name, string sign) : IComponent
{
    /// <summary>The most visible characters of a label, and the most UTF-16 units a field of a form takes for them.</summary>
    public const int MaxLabel = 3, MaxLabelUnits = 12;

    /// <summary>The person's colour, 0 to 9; null: made from the key.</summary>
    public int? Colour { get; init; }

    /// <summary>The person's label; empty or too long: made from the name.</summary>
    public string Label { get; init; } = "";

    /// <summary>The small mark of a row of a list.</summary>
    public bool Small { get; init; }

    /// <summary>A label as it may be kept: at most three visible characters (what a reader counts as one, also an emoji) and no control character; else empty.</summary>
    public static string CleanLabel(string? text)
    {
        var label = (text ?? "").Trim();
        if (label.Length is 0 or > MaxLabelUnits || label.Any(char.IsControl)) return "";
        return new StringInfo(label).LengthInTextElements <= MaxLabel ? label : "";
    }

    /// <summary>The colour: the chosen one, else a stable hash (FNV-1a, 32 bit) over the UTF-16 units of the key.</summary>
    public static int ColourOf(string key, int? chosen = null)
    {
        if (chosen is >= 0 and <= 9) return chosen.Value;
        var hash = 2166136261u;
        foreach (var ch in key) hash = unchecked((hash ^ ch) * 16777619u);
        return (int)(hash % 10);
    }

    /// <summary>The label: the chosen one, else the first letter or digit of each of the first two words of the name (words stand apart by a space: "Home Assistant" is HA), or the first three letters and digits of a single one ("Dev-Desktop" is DEV), in capitals; "?" for a name without any.</summary>
    public static string LabelOf(string name, string? chosen = null)
    {
        if (CleanLabel(chosen) is { Length: > 0 } own) return own;
        var words = new List<List<Rune>>();
        var open = false;
        foreach (var rune in name.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) { open = false; continue; }
            if (!Rune.IsLetter(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.DecimalDigitNumber) continue;
            if (!open) { words.Add([]); open = true; }
            words[^1].Add(rune);
        }
        if (words.Count == 0) return "?";
        Rune[] two = words.Count > 1 ? [words[0][0], words[1][0]] : [.. words[0].Take(MaxLabel)];
        return string.Concat(two.Select(r => Rune.ToUpperInvariant(r).ToString()));
    }

    /// <summary>The same mark written straight into a cell (no object per row).</summary>
    public static void Write(ref Html h, string key, string name, string sign, int? colour = null, string? label = null, bool small = false)
    {
        h.Open(Tag.Span); h.Class("mk"u8); h.Class("cat-" + ColourOf(key, colour).ToString(CultureInfo.InvariantCulture)); if (small) h.Class("mk-s"u8);
        h.Set(Attr.Data("l"), LabelOf(name, label)); h.Set(Attr.AriaHidden, "true");
        h.Open(Tag.I); Icon.Write(ref h, sign); h.Close(Tag.I);
        h.Close(Tag.Span);
    }

    public void Write(ref Html h) => Write(ref h, key, name, sign, Colour, Label, Small);
}
