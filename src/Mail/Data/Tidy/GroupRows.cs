using Base.Core;
using Mail.Inbox;

namespace Mail.Tidy;

/// <summary>The groups a look-through finds (Aufräumen, DECISIONS 64). <see cref="Nothing"/> is the answer for a sort that belongs to none.</summary>
public static class Groups
{
    public const string Newsletters = "newsletters", Offers = "offers", Parcels = "parcels", Bills = "bills", Codes = "codes", Appointments = "appointments", Reviews = "reviews", Networks = "networks", Nothing = "none";
    public static readonly string[] All = [Newsletters, Offers, Parcels, Bills, Codes, Appointments, Reviews, Networks];
    /// <summary>Found by plain rules, without the AI.</summary>
    public static readonly string[] ByRule = [Newsletters, Codes, Networks];

    /// <summary>
    /// The days a rule waits from a mail's arrival, by the mail's group, because these groups mean OLD mail: newsletters, network notices and review requests move when they arrive, codes after a day, parcels and bills
    /// after 14 days, offers and appointments after 60 (many are still ahead; a parcel whose mail does not say that it came waits as long, <see cref="RuleRunner"/>). A mail nobody judged (null) waits 14 days.
    /// </summary>
    public static int WaitDays(string? group) => group switch { Newsletters or Networks or Reviews => 0, Codes => 1, Offers or Appointments => GroupSql.LongDays, _ => LongestWait };

    public const int LongestWait = 14;

    /// <summary>Where the mails of a group go unless the person chose otherwise (the owner's plan).</summary>
    public static GroupTarget DefaultTarget(string group) => group switch
    {
        Offers or Codes or Reviews => new(TargetKind.Trash, null),
        Bills => new(TargetKind.Folder, "Rechnungen"),
        _ => new(TargetKind.Archive, null),
    };
}

/// <summary>Where a group's mails go: the archive, the trash, or the folder of that name.</summary>
public static class TargetKind
{
    public const string Archive = "archive", Trash = "trash", Folder = "folder";
    public static readonly string[] All = [Archive, Trash, Folder];
}

public sealed record GroupTarget(string Target, string? Folder);

/// <summary>Who judged a sort.</summary>
public static class JudgedBy
{
    public const string Rule = "rule", Ai = "ai";
}

public static class LookState
{
    public const string None = "none", Running = "running", Done = "done", Stopped = "stopped", Failed = "failed";
}

/// <summary>The steps of a look-through, in order.</summary>
public static class LookStep
{
    public const string Reading = "reading", Marks = "marks", Rules = "rules", Ai = "ai";
}

/// <summary>
/// How far the newest look-through of the person is. <paramref name="Done"/> and <paramref name="Total"/> count the sorts asked of the AI in this run; <paramref name="Left"/>: sorts nobody judged yet when it ended
/// (a cap, the AI off, or a stop). <paramref name="Error"/>: the AI's code when it could not be asked.
/// </summary>
public sealed record LookProgress(string State, string Step, int Done, int Total, int Calls, int Left, string? Error = null, DateTimeOffset? Started = null, DateTimeOffset? Finished = null)
{
    public static readonly LookProgress Never = new(LookState.None, "", 0, 0, 0, 0);
}

/// <summary>A group as the person sees it: how many mails, where they would go, whether the AI still has to look, and the newest nine as examples.</summary>
public sealed record GroupSummary(string Group, int Count, GroupTarget Target, bool AiNeeded, IReadOnlyList<MailRow> Examples);

public sealed record GroupsView(IReadOnlyList<GroupSummary> Groups, LookProgress Look);

/// <summary>A group by its key.</summary>
public sealed record GroupQuery(string Group)
{
    public static Error? Check(string group)
    {
        var v = new Validator();
        v.OneOf("group", group, Groups.All);
        return v.Error;
    }
}

/// <summary>A sender of a group. <paramref name="NewestReadArrived"/>: when the newest mail of this sender that is read arrived at the server; when the person read it is not known.</summary>
public sealed record SenderRow(string Address, string Name, int Count, DateTimeOffset? NewestReadArrived, DateTimeOffset? Unsubscribed = null);

public sealed record SendersView(IReadOnlyList<SenderRow> Senders, bool More);

/// <summary>The orders of the mails of a group: fixed words, never text of a request in SQL. Anything else is <see cref="Newest"/>.</summary>
public static class GroupOrder
{
    public const string Newest = "newest", Oldest = "oldest", Subject = "subject";
    public static readonly string[] All = [Newest, Oldest, Subject];

    public static string Of(string? word) => word is Oldest or Subject ? word : Newest;
}

/// <summary>One numbered page of the mails of a group, or of one sender in it; <paramref name="Search"/> looks in subject, first words and sender, <paramref name="Unread"/> keeps the unread ones, <paramref name="Order"/> is a word of <see cref="GroupOrder"/>.</summary>
public sealed record GroupMailQuery(string Group, string? Sender = null, int Page = 1, int Limit = PageRequest.DefaultLimit, string? Search = null, bool Unread = false, string? Order = null)
{
    public const int MaxSearch = 200;

    /// <summary>The search as it is used: trimmed and at most <see cref="MaxSearch"/> letters (never half of one).</summary>
    public static string Cut(string? text)
    {
        var search = (text ?? "").Trim();
        if (search.Length <= MaxSearch) return search;
        var cut = char.IsHighSurrogate(search[MaxSearch - 1]) ? MaxSearch - 1 : MaxSearch;
        return search[..cut];
    }
}

public sealed record GroupMails(IReadOnlyList<MailRow> Items, long Total, int Number);

public sealed record SetTargetInput(string Group, string Target, string? Folder = null);

/// <summary>"Not this one": a sender (its address), or one mail (account and id), in a group.</summary>
public sealed record RefusalInput(string Group, string? Sender = null, Guid? Account = null, string? Id = null);

/// <summary>The id of the remembered "no", to take it back.</summary>
public sealed record Refusal(Guid Id);

/// <summary>A mail of a group, by account and lasting id.</summary>
public sealed record KeptQuery(string Group, Guid Account, string Id);

public sealed record KeptState(bool Mail = false, bool Sender = false);
