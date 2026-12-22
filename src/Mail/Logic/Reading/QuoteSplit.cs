namespace Mail.Reading;

/// <summary>A run of a mail's text: what the writer wrote, or quoted text.</summary>
public readonly record struct TextRun(string Text, bool Quote);

/// <summary>
/// Cuts a plain text into what was written and what is quoted: lines that start with ">" and the line that introduces them ("Am … schrieb …:", "On … wrote:", also when it is wrapped over two lines). Nothing is dropped
/// but the empty lines at the edges of a run.
/// </summary>
public static class QuoteSplit
{
    public static IReadOnlyList<TextRun> Split(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var quoted = new bool[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsQuote(lines[i])) continue;
            quoted[i] = true;
            // empty lines between quoted lines belong to the quote
            var before = i - 1;
            while (before >= 0 && lines[before].Trim().Length == 0) before--;
            if (before >= 0 && quoted[before]) { for (var j = before + 1; j < i; j++) quoted[j] = true; continue; }
            // the first line of a quote: the line that introduces it goes with it
            if (before < 0 || !lines[before].TrimEnd().EndsWith(':')) continue;
            var start = IsAttribution(lines[before]) ? before : before > 0 && Opens(lines[before - 1]) && IsAttribution(lines[before - 1].TrimEnd() + " " + lines[before].Trim()) ? before - 1 : -1;
            if (start < 0) continue;
            if (start == before && before > 0 && lines[before].TrimStart().StartsWith("schrieb ", StringComparison.Ordinal) && Opens(lines[before - 1])) start = before - 1;
            for (var j = start; j < i; j++) quoted[j] = true;
        }

        var runs = new List<TextRun>();
        var from = 0;
        for (var i = 1; i <= lines.Length; i++)
        {
            if (i < lines.Length && quoted[i] == quoted[from]) continue;
            var (a, b) = (from, i);
            while (a < b && lines[a].Trim().Length == 0) a++;
            while (b > a && lines[b - 1].Trim().Length == 0) b--;
            if (b > a) runs.Add(new TextRun(string.Join('\n', lines[a..b]), quoted[from]));
            from = i;
        }
        return runs;
    }

    private static bool IsQuote(string line) => line.TrimStart().StartsWith('>');

    private static bool Opens(string line) => line.TrimStart() is var l && (l.StartsWith("On ", StringComparison.Ordinal) || l.StartsWith("Am ", StringComparison.Ordinal));

    private static bool IsAttribution(string line)
    {
        var l = line.Trim();
        if (!l.EndsWith(':') || l.Length > 300) return false;
        if (l.Contains("schrieb ", StringComparison.Ordinal) || l.EndsWith("schrieb:", StringComparison.Ordinal)) return true;
        return l.StartsWith("On ", StringComparison.Ordinal) && (l.EndsWith(" wrote:", StringComparison.Ordinal) || l.EndsWith(">wrote:", StringComparison.Ordinal));
    }
}
