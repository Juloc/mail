namespace Mail.Organize;

/// <summary>The mails of a conversation an action of the reading page is about: the person's account and the lasting ids of the mails the page showed.</summary>
public sealed record ConversationMails(Guid Account, IReadOnlyList<string> Ids)
{
    /// <summary>A page shows at most 100 mails, and the opened one beside them when it is older.</summary>
    public const int Max = MailSelection.MaxMails + 1;
}

/// <summary>A folder a mail lies in, with the folder's role.</summary>
public sealed record MailPlacing(string Folder, string Role);

/// <summary>Where one mail of a conversation lies now, by Mail's copy (a mail no folder holds is in All Mail, which the copy does not keep).</summary>
public sealed record PlacedMail(string Id, IReadOnlyList<MailPlacing> Places)
{
    // the folders a step can take a mail from, the best first. Not the views (starred, important): a move out of them would only take the mark off
    private static readonly string[] Order = ["inbox", "label", "junk", "sent", "drafts", "archive", "all"];

    public static bool Holds(string role) => role == "trash" || Order.Contains(role);

    public bool InTrash => Places.Any(p => p.Role == "trash");

    public string? Inbox => Places.FirstOrDefault(p => p.Role == "inbox")?.Folder;

    public string? Trash => Places.FirstOrDefault(p => p.Role == "trash")?.Folder;

    /// <summary>The mail lies in Sent and nowhere else: the person's own answer in a conversation.</summary>
    public bool OnlySent => Places.Count > 0 && Places.All(p => p.Role == "sent");

    /// <summary>The folder a move into <paramref name="target"/> takes this mail from: always the inbox when it lies there, also when it carries the target's label already; null when there is nothing to move.</summary>
    public string? MoveFrom(string target) =>
        InTrash ? null : Inbox is { } inbox && inbox != target ? inbox : Places.Any(p => p.Folder == target) ? null : Best;

    /// <summary>The folder a step on the whole conversation takes this mail from: the inbox first, then a label, spam, sent, drafts, the archive, All Mail. Null: none but the trash.</summary>
    public string? Best => Places.Where(p => Order.Contains(p.Role)).OrderBy(p => Array.IndexOf(Order, p.Role)).ThenBy(p => p.Folder, StringComparer.Ordinal).FirstOrDefault()?.Folder;
}
