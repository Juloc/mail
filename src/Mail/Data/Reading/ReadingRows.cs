using Mail.Data.Mailbox;

namespace Mail.Reading;

/// <summary>
/// The conversation the reading page asks for: the person's account and the lasting id of the mail opened. <paramref name="All"/>: also the older mails. <paramref name="MarkRead"/>: mark the unread ones that are shown as read
/// (the page says so only for a person who may change mail). <paramref name="Quick"/>: answer at once with what is at hand (<see cref="Conversation.More"/>); the reading page asks so, everybody else waits for the whole.
/// <paramref name="Opening"/>: names one opening of the page, so that it and its part mark each mail read once.
/// </summary>
public sealed record ConversationQuery(Guid Account, string Id, bool All = false, bool MarkRead = false, bool Quick = false, Guid? Opening = null)
{
    /// <summary>How many mails of a conversation a page shows at first, and at most with "all".</summary>
    public const int Newest = 10, MaxAll = 100;

    /// <summary>A mail id is short and has no control character; anything else is "not found".</summary>
    public static bool IsId(string? id) => id is { Length: > 0 and <= 200 } && !id.Any(char.IsControl);
}

/// <summary>Whether the sender of a mail is proven (DECISIONS 75). <see cref="None"/>: the person's own mail, or only its head is known; <see cref="Unknown"/>: a mailbox that is not Gmail, where nobody says it.</summary>
public enum SenderProof { None, Confirmed, Unconfirmed, Forged, Unknown }

/// <summary>One mail as the page shows it. <see cref="Framed"/>: it is an HTML mail that plain text does not show well (it goes into the locked frame once there is one). <see cref="Cut"/>: the text was cut.</summary>
public sealed record ShownMail(string Id, string From, bool Own, IReadOnlyList<string> To, IReadOnlyList<string> Cc, DateTimeOffset Date,
    string Text, bool Framed, bool Cut, bool TooBig, IReadOnlyList<ThreadFile> Files, bool OutsidePictures = false, Base.Ui.LockedSize Size = Base.Ui.LockedSize.Long, bool Suspicious = false, bool Held = false, string? Code = null, bool Partial = false, SenderProof Proof = SenderProof.None);

/// <summary>The HTML of one mail, for its locked frame. <paramref name="Pictures"/>: with the pictures from outside fetched and put in.</summary>
public sealed record MailHtmlQuery(Guid Account, string Id, bool Pictures = false);

/// <summary>The HTML to send. <paramref name="Pictures"/>: it with marks and the pictures from outside to write into it; null: it is sent without them. <paramref name="Own"/>: the marks and the mail's own pictures to write into <paramref name="Html"/>; null: it is sent as it is.</summary>
public sealed record MailHtml(string Html, Mail.Reading.MarkedMail? Pictures = null, Mail.Reading.MarkedMail? Own = null);

/// <summary>Where mails of the conversation lie: the role of the folder and its name.</summary>
public sealed record FolderTag(string Role, string Name);

/// <summary>
/// A conversation, the newest mail first. <see cref="Older"/>: how many older mails are not shown. <see cref="Starred"/>: a shown mail is starred. <see cref="InInbox"/>: a shown mail lies in the inbox. <see cref="InTrash"/>: the opened mail lies in the trash.
/// <see cref="More"/>: the mailbox is still asked and the page will be told. <see cref="Coming"/>: a text is not here yet, its head and first words stand in its place. <see cref="Pending"/>: slow, and still being read.
/// </summary>
public sealed record Conversation(string Subject, string AccountName, string Address, IReadOnlyList<FolderTag> Folders, IReadOnlyList<ShownMail> Mails, int Older,
    bool Starred = false, bool InInbox = false, bool InTrash = false, bool Slow = false, bool More = false, bool Coming = false, bool Pending = false);

/// <summary>One file of one mail, for a download.</summary>
public sealed record MailFileQuery(Guid Account, string Id, string Part);

/// <summary>
/// How long a person waits for Gmail: for the mails of a page (then the page shows Mail's copy), for marking them read (nobody waits for that), for a file, for a search (then the page shows what there is) and for the HTML
/// of a frame. Registered once; a test sets short ones.
/// </summary>
public sealed record ReadLimits(TimeSpan Read, TimeSpan Mark, TimeSpan File, TimeSpan? Search = null, TimeSpan? Frame = null)
{
    public static readonly ReadLimits Default = new(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));

    public TimeSpan SearchWait => Search ?? TimeSpan.FromSeconds(4);
    public TimeSpan FrameWait => Frame ?? (Read > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(15) : Read);
}
