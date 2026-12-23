namespace Mail.Places;

/// <summary>The short form of a sender for a row of the list: the display name, or the address when there is no name. The full value stays in the title of the row.</summary>
public static class SenderName
{
    /// <summary>The recipients of a mail as the copy keeps them, one a line.</summary>
    public static string[] Lines(string? to) => (to ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Whom a mail went to, short: the first name, and how many more. Empty without one.</summary>
    public static (string First, int More) Recipients(string? to) => Lines(to) is { Length: > 0 } all ? (Of(all[0]), all.Length - 1) : ("", 0);

    public static string Of(string? from)
    {
        var s = (from ?? "").Trim();
        var lt = s.IndexOf('<');
        if (lt < 0) return Unquote(s);
        var name = Unquote(s[..lt]);
        if (name.Length > 0) return name;
        var gt = s.IndexOf('>', lt + 1);
        var inner = (gt < 0 ? s[(lt + 1)..] : s[(lt + 1)..gt]).Trim();
        return inner.Length > 0 ? inner : s.Replace("<", "").Replace(">", "").Trim();
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1].Replace("\\\"", "\"");
        return s.Replace("\"", "").Trim();
    }
}
