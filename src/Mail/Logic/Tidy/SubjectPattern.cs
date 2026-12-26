using System.Globalization;
using System.Text;

namespace Mail.Tidy;

/// <summary>
/// The pattern of a subject (DECISIONS 64): what stays the same from mail to mail of one kind. Lower case; every word that holds a digit (numbers, dates, times, amounts, codes, order numbers), every address and link and every name of a
/// month or weekday goes; only letters are left, words one blank apart, at most <see cref="Most"/>. With the sender it names a "sort", which is judged once, never each mail.
/// </summary>
public static class SubjectPattern
{
    public const int Most = 60;

    private static readonly HashSet<string> Dates = new(StringComparer.Ordinal)
    {
        "januar", "februar", "märz", "april", "mai", "juni", "juli", "august", "september", "oktober", "november", "dezember",
        "january", "february", "march", "may", "june", "july", "october", "december",
        "jan", "feb", "mär", "apr", "jun", "jul", "aug", "sep", "sept", "okt", "oct", "nov", "dez", "dec",
        "montag", "dienstag", "mittwoch", "donnerstag", "freitag", "samstag", "sonnabend", "sonntag",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
    };

    public static string Of(string? subject)
    {
        var pattern = new StringBuilder(Most);
        var word = new StringBuilder();
        foreach (var token in (subject ?? "").ToLower(CultureInfo.InvariantCulture).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Contains('@') || token.Contains("://", StringComparison.Ordinal) || token.StartsWith("www.", StringComparison.Ordinal) || token.Any(char.IsDigit)) continue;
            word.Clear();
            // one pass more than the token, so its last word is taken too; a mark between letters parts them ("sale-end" is two words)
            for (var i = 0; i <= token.Length; i++)
            {
                if (i < token.Length && char.IsLetter(token[i])) { word.Append(token[i]); continue; }
                if (word.Length > 0 && !Dates.Contains(word.ToString()))
                {
                    if (pattern.Length > 0) pattern.Append(' ');
                    pattern.Append(word);
                }
                word.Clear();
            }
            if (pattern.Length >= Most) break;
        }
        if (pattern.Length > Most) pattern.Length = Most;
        return pattern.ToString().TrimEnd();
    }
}
