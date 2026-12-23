using Mail.Data.Mailbox;

namespace Mail.Compose;

/// <summary>The mail in the person's writing window, as the window shows it: the fields, the names and sizes of its files, and what went wrong with the last step. <see cref="Key"/> is empty when no window is open.</summary>
public sealed record WritingView(Guid Key, string Mode, Guid? AccountId, string To, string Cc, string Bcc, string Subject, string Text, IReadOnlyList<WritingFile> Files, string? Problem, int LeftOut, bool Changed,
    IReadOnlyList<FromChoice> Accounts)
{
    public string ToName { get; init; } = "";
    public static readonly WritingView None = new(Guid.Empty, "", null, "", "", "", "", "", [], null, 0, false, []);
    public bool Open => Key != Guid.Empty;
}

public sealed record WritingFile(string Name, long Size)
{
    /// <summary>How the window names a kept file: size and name, which stay the same when another file is taken out (a place in the list does not).</summary>
    public static string KeyOf(string name, long size) => size.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + name;

    public string Key => KeyOf(Name, Size);
}

/// <summary>What to start writing: the mail answered, forwarded or opened (or nothing: a new mail), and <see cref="Origin"/>, the words of the link, so the same link again shows the window there is.</summary>
public sealed record StartRequest(ComposeRequest Compose, string Origin);

/// <summary>What the window posts: its key, the fields as typed (the addresses as one line each), the keys of the kept files the person took out (<see cref="WritingFile.Key"/>) and the newly chosen ones.</summary>
public sealed record WritingEdit(Guid Key, Guid? AccountId, string To, string Cc, string Bcc, string Subject, string Text, IReadOnlyList<string> Removed, IReadOnlyList<OutgoingFile> NewFiles);

/// <summary>A draft of the mailbox a window was opened from: it goes to the trash once it is saved again, sent or thrown away.</summary>
public sealed record OldDraft(Guid Account, string Id);

/// <summary>The mail put into the outbox by the window, and the draft it came from.</summary>
public sealed record WritingSent(Guid Outbox, OldDraft? Draft);

/// <summary>Whether the mail that was open before went into the drafts to make room.</summary>
public sealed record WritingStarted(bool KeptFirst);

/// <summary>A person of the own mail, for the address field.</summary>
public sealed record PersonHint(string Name, string Address);
