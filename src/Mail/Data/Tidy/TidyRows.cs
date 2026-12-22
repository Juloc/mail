using Base.Core;

namespace Mail.Tidy;

/// <summary>The states of a <c>mail_tidy</c> row.</summary>
public static class TidyState
{
    public const string Proposed = "proposed", Moved = "moved", Undone = "undone", Dismissed = "dismissed", Kept = "kept";
}

/// <summary>One row of the tidy page: the head of the mail as it was in the inbox (sender, subject, date), the label it goes or went to, and when it was decided.</summary>
public sealed record TidyRow(Guid Id, Guid AccountId, string AccountName, string From, string Subject, DateTimeOffset? Date, string TargetId, string TargetName, DateTimeOffset? Decided, string GmailId = "");

/// <summary>What the tidy page shows: the open proposals, and the mails moved by themselves in the last seven days.</summary>
public sealed record TidyView(IReadOnlyList<TidyRow> Proposed, IReadOnlyList<TidyRow> Moved);

/// <summary>What the page sends: which button (<see cref="Move"/> or <see cref="Dismiss"/>) and the ticked rows.</summary>
public sealed record TidyPick(string Act, IReadOnlyList<Guid> Ids)
{
    public const string Move = "move", Dismiss = "dismiss";
    public const int MaxRows = 200;

    public Error? Check()
    {
        var v = new Validator();
        v.OneOf("act", Act, [Move, Dismiss]);
        if (Ids.Count == 0) return Error.Invalid("tidy.nothing", "Nothing is ticked.");
        if (Ids.Count > MaxRows) v.Fail("ids", Validator.TooLong);
        return v.Error;
    }
}

/// <summary>
/// How many mails a move or a dismissal changed, and how many proposals were dropped because the mail had left the inbox. <see cref="Failed"/>: how many stay open because the mailbox failed after others were moved.
/// <see cref="Already"/>: how many were in their label already, so nothing moved for them (a second try after a lost answer).
/// </summary>
public sealed record TidyDone(int Changed, int Gone, int Failed = 0, int Already = 0)
{
    /// <summary>The same in words, only when there is something beyond "done".</summary>
    public string? Result => (Already, Failed) switch
    {
        (0, 0) => null,
        (_, 0) => $"{Already} were in their label already, nothing was moved twice. Moved now: {Changed}.",
        _ => $"{Changed + Already} mails are in their label ({Changed} moved now). {Failed} failed and stay open: try again.",
    };
}
