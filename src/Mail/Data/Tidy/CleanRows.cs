using Base.Core;

namespace Mail.Tidy;

/// <summary>One mail a person named: the account and the mail's lasting id.</summary>
public sealed record MailPick(Guid Account, string Id);

/// <summary>
/// One group as the person left it before "Aufräumen": the whole group, or only the <paramref name="Senders"/> and <paramref name="Mails"/> named; without what was unticked (<paramref name="SkipSenders"/>, <paramref name="SkipMails"/>),
/// which is also remembered as "no". <paramref name="Shown"/>: how many mails of it the page showed; a run that would take more is not started (null: nothing was shown).
/// </summary>
public sealed record CleanChoice(string Group, IReadOnlyList<string>? Senders = null, IReadOnlyList<MailPick>? Mails = null, IReadOnlyList<string>? SkipSenders = null, IReadOnlyList<MailPick>? SkipMails = null, int? Shown = null);

public sealed record CleanInput(IReadOnlyList<CleanChoice> Choices)
{
    public const int MaxNamed = 5000;

    public Error? Check()
    {
        var v = new Validator();
        if (Choices is not { Count: > 0 }) v.Fail("choices", Validator.Required);
        else
            foreach (var c in Choices)
            {
                v.OneOf("group", c.Group, Groups.All);
                if ((c.Senders?.Count ?? 0) + (c.Mails?.Count ?? 0) + (c.SkipSenders?.Count ?? 0) + (c.SkipMails?.Count ?? 0) > MaxNamed) v.Fail("choices", Validator.TooLong);
            }
        return v.Error;
    }
}

/// <summary>The state of a run; <see cref="Undo"/> is the state of taking it back (null: not asked).</summary>
public static class RunState
{
    public const string Running = "running", Done = "done", Stopped = "stopped", Failed = "failed";
}

public static class ItemState
{
    public const string Waiting = "waiting", Moved = "moved", Kept = "kept", Gone = "gone", Failed = "failed", Restored = "restored", Lost = "lost";
}

/// <summary>A group of a run. <paramref name="Reason"/>: why mails of it could not be moved (a code with a text), when some could not.</summary>
public sealed record RunGroup(string Group, int Total, int Moved, int Failed, string? Reason);

/// <summary>
/// A run and how far it is. <paramref name="Kept"/>: mails a guard kept at the last look before the move. <paramref name="Gone"/>: already moved or removed by somebody else. <paramref name="Restored"/> and <paramref name="Lost"/> count
/// after taking it back; <c>Lost</c> could not be brought back.
/// </summary>
public sealed record RunView(Guid Id, string State, string? Undo, int Total, int Waiting, int Moved, int Kept, int Gone, int Failed, int Restored, int Lost, bool CanUndo, DateTimeOffset Created, IReadOnlyList<RunGroup> Groups, Guid? Rule = null);

/// <summary>Which run; null: the newest one the person started by hand.</summary>
public sealed record RunQuery(Guid? Id = null);

public sealed record RunsView(IReadOnlyList<RunView> Runs);
