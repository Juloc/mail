namespace Mail.Inbox;

/// <summary>
/// Names as a person orders them: numbers by their value (Projekt 1, 2, 10), letters without case, an umlaut beside its letter (the app runs without the system's language tables, so that is done here, as the database does for
/// the lists).
/// </summary>
internal sealed class NaturalOrder : IComparer<string>
{
    public static readonly NaturalOrder Instance = new();

    public int Compare(string? a, string? b)
    {
        var (x, y) = (Folded(a ?? ""), Folded(b ?? ""));
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                var (m, n) = (i, j);
                while (m < x.Length && char.IsAsciiDigit(x[m])) m++;
                while (n < y.Length && char.IsAsciiDigit(y[n])) n++;
                var (left, right) = (x[i..m].TrimStart('0'), y[j..n].TrimStart('0'));
                var number = left.Length != right.Length ? left.Length - right.Length : string.CompareOrdinal(left, right);
                if (number != 0) return number;
                (i, j) = (m, n);
                continue;
            }
            if (x[i] != y[j]) return x[i] - y[j];
            i++;
            j++;
        }
        return x.Length - i - (y.Length - j);
    }

    private static string Folded(string name) => name.ToLowerInvariant().Replace('ä', 'a').Replace('ö', 'o').Replace('ü', 'u').Replace("ß", "ss");
}
