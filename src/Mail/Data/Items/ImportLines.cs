using Base.Core;

namespace Mail.Items;

/// <summary>
/// The pure part of the import assistant (<see cref="ItemsImportPage"/>): a pasted text becomes a list of titles, one per line. A line loses its spaces and a leading list mark ("- ", "* ", a bullet);
/// empty lines are dropped. Too many lines or a line too long is never cut quietly: it is a wrong field the person sees (FORM-02). The same rules run again in <see cref="CreateItems"/>, because the
/// page's hidden fields are only the person's own text and are never trusted.
/// </summary>
internal static class ImportLines
{
    /// <summary>The most entries one import makes; a longer paste is refused, not cut.</summary>
    public const int Most = 50;

    /// <summary>The longest pasted text the page accepts: <see cref="Most"/> lines of the longest title and their line breaks.</summary>
    public const int MaxText = Most * (200 + 2);

    public static IReadOnlyList<string> Parse(string text)
    {
        var lines = new List<string>();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 1 && line[0] is '-' or '*' or '•' && line[1] == ' ') line = line[2..].Trim();
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }

    /// <summary>The titles are good: at least one, at most <see cref="Most"/>, each a valid title. <paramref name="field"/> is the field a failure is shown at.</summary>
    public static Error? Check(IReadOnlyList<string> titles, string field)
    {
        var v = new Validator();
        if (titles.Count == 0) v.Fail(field, Validator.Required);
        else if (titles.Count > Most) v.Fail(field, "too_many");
        else if (titles.Any(t => !ItemInput.Clean(t, "").Check.Ok)) v.Fail(field, Validator.TooLong);
        return v.Error;
    }
}
