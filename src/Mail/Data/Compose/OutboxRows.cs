namespace Mail.Compose;

/// <summary>A mail of the outbox as the compose page shows it again: the fields, the names of the files (their contents stay in the row) and where it stands. <see cref="NextTry"/> only while it waits after a failed try.</summary>
public sealed record OutboxView(Guid Id, string State, string? Reason, DateTimeOffset? NextTry, IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Text,
    Guid? AccountId, IReadOnlyList<string> Files, IReadOnlyList<FromChoice> Accounts)
{
    public bool Sending => State == "sending";
    public IReadOnlyList<long> FileSizes { get; init; } = [];
}

/// <summary>What the person wrote over a mail of the outbox: the fields with the newly chosen files, and which of the row's files (by position) stay.</summary>
public sealed record OutboxEdit(Guid Id, ComposeInput Mail, IReadOnlyList<int> Keep);

/// <summary>The person's mails that did not leave: how many failed and how many wait after a failed try, with the oldest of each to open.</summary>
public sealed record OutboxState(int Failed, Guid? FirstFailed, int Waiting, Guid? FirstWaiting);
