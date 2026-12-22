using Base.Core;

namespace Mail.Organize;

/// <summary>
/// The mails an action is about: one folder of one account of the caller and up to 100 UIDs in it (F2). Every action of a list or of the AI names mails this way; a list that holds mails of
/// several folders is acted on once per folder.
/// </summary>
/// <param name="Account">The id of the account (list_folders gives it).</param>
/// <param name="Folder">The folder id the mails are in now, as list_mail gives it.</param>
/// <param name="Uids">The UIDs of the mails in that folder, at most 100.</param>
public record MailSelection(Guid Account, string Folder, IReadOnlyList<uint> Uids)
{
    public const int MaxMails = 100, MaxFolder = 200;

    /// <summary>Every wrong field at once.</summary>
    public Error? Check()
    {
        var v = new Validator();
        if (Account == Guid.Empty) v.Fail("account", Validator.Required);
        v.Text("folder", Folder, MaxFolder);
        More(v);
        if (Uids is null || Uids.Count == 0) v.Fail("uids", Validator.Required);
        else if (Uids.Count > MaxMails) v.Fail("uids", Validator.TooLong);
        else if (Uids.Any(u => u == 0)) v.Fail("uids", Validator.NotValid);
        return v.Error;
    }

    /// <summary>The fields a kind of action adds.</summary>
    protected virtual void More(Validator v) { }

    /// <summary>The UIDs once each, in order.</summary>
    public IReadOnlyList<uint> Distinct() => [.. Uids.Distinct().Order()];
}

/// <summary>Mails and the folder they go into.</summary>
/// <param name="Target">The id of the folder to move them into: a folder of the same account that list_folders showed. Unknown folders are refused.</param>
public sealed record MoveSelection(Guid Account, string Folder, IReadOnlyList<uint> Uids, string Target) : MailSelection(Account, Folder, Uids)
{
    protected override void More(Validator v) => v.Text("target", Target, MaxFolder);
}

/// <summary>Mails to mark read or unread.</summary>
/// <param name="Read">True: mark read. False: mark unread.</param>
public sealed record ReadChange(Guid Account, string Folder, IReadOnlyList<uint> Uids, bool Read) : MailSelection(Account, Folder, Uids);

/// <summary>Mails to star or unstar.</summary>
/// <param name="Starred">True: star. False: take the star off.</param>
public sealed record StarChange(Guid Account, string Folder, IReadOnlyList<uint> Uids, bool Starred) : MailSelection(Account, Folder, Uids);

/// <summary>What an organizing action did: the id of its Undo (what undo_organize takes) and how many mails it touched.</summary>
public sealed record Organized(Guid Id, int Count);

/// <summary>What an Undo did: how many of the mails of the step are as they were again, of how many, and the same in words (an Undo that could not find every mail says so).</summary>
public sealed record Undone(int Count, int Total, string Result);

/// <summary>What a final delete did.</summary>
public sealed record DeletedMails(int Count);

/// <summary>A row of a list as the page names it: the mail's own address.</summary>
public sealed record RowRef(Guid Account, string Folder, uint Uid);
