using Base.Core;

namespace Mail.Organize;

/// <summary>
/// The mails an action is about: one folder of one account of the caller and up to 100 mails in it, each by its lasting id (F2, DECISIONS 36). Every action of a list or of the AI names mails this way; a list that holds mails of
/// several folders is acted on once per folder.
/// </summary>
/// <param name="Account">The id of the account (list_folders gives it).</param>
/// <param name="Folder">The folder id the mails are in, as list_mail or search_mail gave it.</param>
/// <param name="Ids">The ids of the mails, as list_mail, search_mail, read_mail, read_thread or digest gave them, at most 100.</param>
public record MailSelection(Guid Account, string Folder, IReadOnlyList<string> Ids)
{
    public const int MaxMails = 100, MaxFolder = 200, MaxId = 100;

    /// <summary>Every wrong field at once. An empty id (a server without mail ids) passes here and is refused as such by the action.</summary>
    public Error? Check()
    {
        var v = new Validator();
        if (Account == Guid.Empty) v.Fail("account", Validator.Required);
        v.Text("folder", Folder, MaxFolder);
        More(v);
        if (Ids is null || Ids.Count == 0) v.Fail("ids", Validator.Required);
        else if (Ids.Count > MaxMails) v.Fail("ids", Validator.TooLong);
        else if (Ids.Any(i => i is null || i.Length > MaxId || i.Any(char.IsControl))) v.Fail("ids", Validator.NotValid);
        return v.Error;
    }

    /// <summary>The fields a kind of action adds.</summary>
    protected virtual void More(Validator v) { }

    /// <summary>The ids once each.</summary>
    public string[] Distinct() => [.. Ids.Distinct(StringComparer.Ordinal)];
}

/// <summary>Mails and the folder they go into.</summary>
/// <param name="Target">The id of the folder to move them into: a folder of the same account that list_folders showed. Unknown folders are refused.</param>
public sealed record MoveSelection(Guid Account, string Folder, IReadOnlyList<string> Ids, string Target) : MailSelection(Account, Folder, Ids)
{
    protected override void More(Validator v) => v.Text("target", Target, MaxFolder);
}

/// <summary>Mails to mark read or unread.</summary>
/// <param name="Read">True: mark read. False: mark unread.</param>
public sealed record ReadChange(Guid Account, string Folder, IReadOnlyList<string> Ids, bool Read) : MailSelection(Account, Folder, Ids);

/// <summary>Mails to star or unstar.</summary>
/// <param name="Starred">True: star. False: take the star off.</param>
public sealed record StarChange(Guid Account, string Folder, IReadOnlyList<string> Ids, bool Starred) : MailSelection(Account, Folder, Ids);

/// <summary>
/// What an organizing action did: the id of its Undo (what undo_organize takes; all zeros when there is nothing to take back) and how many of the named mails are as asked now.
/// </summary>
/// <param name="Gone">Mails that are neither where they were named nor where they were to go: nothing was done with them.</param>
/// <param name="Already">Mails that were where they were to go before this step (someone else moved them): they are not part of the Undo.</param>
/// <param name="Unchecked">Mails that were not in the folder and could not be looked for elsewhere, because the mailbox stopped answering.</param>
/// <param name="LabelsTaken">True when the step took labels off (the trash and spam do) that only the Undo, for one day, puts back.</param>
public sealed record Organized(Guid Id, int Count, int Gone = 0, int Already = 0, int Unchecked = 0, bool LabelsTaken = false)
{
    /// <summary>The same in words.</summary>
    public string Result => $"Done: {Count} of {Count + Gone + Unchecked} mails."
        + (Already == 0 ? "" : $" {Already} of them were there already; they are not part of the Undo.")
        + (Gone == 0 ? "" : $" {Gone} are not there any more.")
        + (Unchecked == 0 ? "" : $" {Unchecked} could not be checked, because the mailbox stopped answering: try them again.")
        + (LabelsTaken ? " Gmail took their labels off: undo_organize puts them back for one day; after that restore_mail only brings mail back to the inbox." : "");
}

/// <summary>What an Undo did: how many of the mails of the step are as they were again, of how many, and the same in words (an Undo that could not find every mail says so).</summary>
/// <param name="Retry">True when something could not be looked for or put back because the mailbox did not answer: the Undo is kept and can be run again.</param>
public sealed record Undone(int Count, int Total, string Result, bool Retry = false);

/// <summary>What a final delete did.</summary>
/// <param name="Gone">Mails that were not in the trash any more.</param>
public sealed record DeletedMails(int Count, int Gone = 0)
{
    /// <summary>The same in words.</summary>
    public string Result => $"Deleted for good: {Count} of {Count + Gone} mails." + (Gone == 0 ? "" : $" {Gone} are not in the trash any more.");
}

/// <summary>A row of a list as the page names it: the mail's account, folder and lasting id, and the row it was chosen with.</summary>
public sealed record RowRef(Guid Account, string Folder, string Id, Guid Row);
