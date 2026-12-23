namespace Mail.Data.Mailbox;

/// <summary>The Message-IDs that tie a reply to its conversation (In-Reply-To, References). They come from a stranger's mail, so only plain ones are taken; without the angle brackets.</summary>
public static class ThreadIds
{
    /// <summary>The most ids a header gets: the first of the conversation and the last twenty.</summary>
    public const int Last = 20, Most = Last + 1, MaxLength = 250;

    public static bool IsId(string id) => id.Length is > 0 and <= MaxLength && !id.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '<' or '>' or ',');

    /// <summary>The id without brackets and blanks around it, or null when it is no plain id.</summary>
    public static string? Clean(string? id)
    {
        var v = id?.Trim().Trim('<', '>') ?? "";
        return IsId(v) ? v : null;
    }

    public static IReadOnlyList<string> Cut(IEnumerable<string>? ids)
    {
        List<string> all = [.. (ids ?? []).Select(Clean).OfType<string>().Distinct(StringComparer.Ordinal)];
        return all.Count <= Most ? all : [all[0], .. all.Skip(all.Count - Last)];
    }

    /// <summary>What a reply to a mail carries: its own id as In-Reply-To, and its references with it at the end. A mail without an id gets neither.</summary>
    public static (string? InReplyTo, IReadOnlyList<string> References) Reply(string? messageId, IReadOnlyList<string>? references)
    {
        if (Clean(messageId) is not { } id) return (null, []);
        return (id, Cut((references ?? []).Where(r => Clean(r) != id).Append(id)));
    }
}
