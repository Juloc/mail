using Base.Core;

namespace Mail.Tidy;

/// <summary>A sender of a rule. <paramref name="Out"/>: the person took it out of the group's rule. <paramref name="New"/>: the group's rule met it since the person last looked.</summary>
public sealed record RuleSender(string Address, bool Out, bool New);

/// <summary>What a rule did on one day: <paramref name="Run"/> takes it back.</summary>
public sealed record RuleDay(Guid Run, DateOnly Day, int Moved, DateTimeOffset At, string? Undo);

/// <summary>A rule: for a <paramref name="Group"/>, or else for its <paramref name="Senders"/>. <paramref name="Week"/>: the last seven days, newest first; <paramref name="Last"/>: its newest run of the last 30 days.
/// <paramref name="WaitDays"/>: how many days after its arrival the rule moves a mail (<see cref="Groups.WaitDays"/>); for a rule of senders each mail waits as its group says, and this is the wait of a mail nobody judged.</summary>
public sealed record RuleView(Guid Id, string? Group, GroupTarget Target, DateTimeOffset Created, IReadOnlyList<RuleSender> Senders, RuleDay? Last, IReadOnlyList<RuleDay> Week, int WaitDays);

public sealed record RulesView(IReadOnlyList<RuleView> Rules);

/// <summary>A new "Ab jetzt immer": for a group, or for one or several senders (their addresses). Without a target the group's own, for senders the archive.</summary>
public sealed record SaveRuleInput(string? Group = null, IReadOnlyList<string>? Senders = null, string? Target = null, string? Folder = null)
{
    public const int MaxSenders = 200;

    public Error? Check()
    {
        var v = new Validator();
        if (string.IsNullOrEmpty(Group) == (Senders is not { Count: > 0 })) v.Fail("group", Validator.NotValid);
        if (!string.IsNullOrEmpty(Group)) v.OneOf("group", Group, Groups.All);
        if (Senders is not null)
        {
            if (Senders.Count > MaxSenders) v.Fail("senders", Validator.TooLong);
            foreach (var s in Senders.Take(MaxSenders)) v.Text("senders", s, 320);
        }
        if (Target is not null) v.OneOf("target", Target, TargetKind.All);
        v.Text("folder", Folder, 200, min: Target == TargetKind.Folder ? 1 : 0);
        return v.Error;
    }
}

public sealed record RuleTargetInput(Guid Id, string Target, string? Folder = null);

public sealed record RuleSenderInput(Guid Id, string Sender, bool Out);

public sealed record RuleSaved(Guid Id);

/// <summary>A sender by its address.</summary>
public sealed record SenderInput(string Sender)
{
    public string Address => Sender.Trim().ToLowerInvariant();

    public Error? Check()
    {
        var v = new Validator();
        v.Text("sender", Sender, 320);
        return v.Error;
    }
}

/// <summary>How a sender was unsubscribed: by one click, by a mail, or not by Mail: a link for the person.</summary>
public static class Unsubscribed
{
    public const string OneClick = "oneclick", Mail = "mail", Link = "link";
}

/// <summary>
/// An unsubscribe as it was asked: the sender, the way (<see cref="Unsubscribed"/>) and the fingerprint <c>shown</c> of what the question held. The press and the tool call carry all three; a question carries the sender and at most the way.
/// </summary>
public sealed record UnsubscribeInput(string Sender, string? Way = null, string? Shown = null)
{
    public string Address => Sender.Trim().ToLowerInvariant();

    public Error? Check()
    {
        var v = new Validator();
        v.Text("sender", Sender, 320);
        if (Way is not null) v.Text("way", Way, 20);
        if (Shown is not null) v.Text("shown", Shown, 100);
        return v.Error;
    }

    /// <summary>For what acts or asks a yes: the way and the fingerprint are needed, else it is not what was shown.</summary>
    public Error? CheckPress() => Check() ?? (Way is null || Shown is null ? Error.Conflict("tidy.unsubscribe_changed", "Read it first (read_unsubscribe) and send its way and shown.") : null);
}

/// <summary><paramref name="Link"/> only when the person has to open it; <paramref name="At"/> only when Mail did it.</summary>
public sealed record UnsubscribeResult(string How, string? Link, DateTimeOffset? At);
