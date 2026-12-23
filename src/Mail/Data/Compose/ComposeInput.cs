using Base.Core;
using Base.Ui;
using Mail.Data.Mailbox;
using MimeKit;

namespace Mail.Compose;

/// <summary>What a person writes: recipients as separate addresses, the subject, the text, the id of the mail it answers, the attached files and the account it is written from (the first by name when left out).</summary>
public sealed record ComposeInput(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Text, string? InReplyTo, IReadOnlyList<OutgoingFile> Files, Guid? AccountId = null)
{
    /// <summary>The id the form was given when it was shown: the same form sent twice (a double click) is one mail.</summary>
    public Guid? Key { get; init; }

    /// <summary>The Message-IDs of the conversation, oldest first; the mail answered is the last.</summary>
    public IReadOnlyList<string>? References { get; init; }

    public OutgoingMail ToMail() => new(To, Cc, Bcc, Subject, Text, InReplyTo, Files, References: References);
}

/// <summary>
/// What the compose page opens with: empty, a reply, a reply to all or a forward of a mail of the account <see cref="AccountId"/> (the first by name when left out). The mail is named by its lasting id (<see cref="MailId"/>, what the
/// reading page says), else by <see cref="FolderId"/> and <see cref="Uid"/>.
/// </summary>
public sealed record ComposeRequest(string Mode, string? FolderId, uint Uid, Guid? AccountId = null, string? MailId = null)
{
    public const string New = "new", Reply = "reply", ReplyAll = "all", Forward = "forward", Draft = "draft";

    /// <summary>The language and time zone of the person, for the line over the quoted text; without them German and UTC.</summary>
    public TextSet? Words { get; init; }
    public TimeZoneInfo? Zone { get; init; }

    /// <summary>Also read the contents of the files that go along (a forward, a draft); without it only their names are read.</summary>
    public bool WithFiles { get; init; }
}

/// <summary>The fields a compose page starts with. <see cref="InsteadOf"/>: the answer goes to the mail's Reply-To, not to this sender; the page says so.
/// <see cref="FileNames"/>: the files that go along (a forwarded mail's, a draft's), <see cref="Files"/> with their contents when they were asked for; <see cref="LeftOut"/>: how many are too many or too large to go.
/// <see cref="Bcc"/> and <see cref="DraftId"/> (the mail's lasting id) are those of a draft that was opened.</summary>
public sealed record ComposeDraft(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Text, string? InReplyTo, IReadOnlyList<FromChoice>? Accounts = null, Guid? AccountId = null,
    string? InsteadOf = null, int LeftOut = 0)
{
    public IReadOnlyList<string> Bcc { get; init; } = [];
    public IReadOnlyList<string> References { get; init; } = [];
    public IReadOnlyList<long> FileSizes { get; init; } = [];
    public IReadOnlyList<string> FileNames { get; init; } = [];
    public IReadOnlyList<OutgoingFile> Files { get; init; } = [];
    public string DraftId { get; init; } = "";
}

/// <summary>An account to write from: its id and the name it is shown with.</summary>
public sealed record FromChoice(Guid Id, string Label);

/// <summary>
/// The checks every mail of a person passes before it is stored or sent (no new package: plain code). No control character (so no CR or LF) in any header field, an address has exactly one @ with text on both sides and no blank,
/// at most 100 recipients in all, a limit for the text and for the files. A wrong field is named, so the form shows every one at once (FORM-02).
/// </summary>
public static class ComposeChecks
{
    /// <summary>The code of an empty "An": it has words of its own.</summary>
    public const string ToMissing = "to_missing";

    public const int MaxRecipients = 100, MaxText = 200_000, MaxFiles = 10, MaxFileBytes = 20 * 1024 * 1024;

    public static Validator Check(ComposeInput mail, bool requireTo)
    {
        var v = new Validator();
        if (requireTo && mail.To.Count == 0) v.Fail("to", ToMissing);
        Addresses(v, "to", mail.To);
        Addresses(v, "cc", mail.Cc);
        Addresses(v, "bcc", mail.Bcc);
        if (mail.To.Count + mail.Cc.Count + mail.Bcc.Count > MaxRecipients) v.Fail("to", Validator.OutOfRange);
        if (HasControl(mail.Subject) || mail.Subject.Length > 300) v.Fail("subject", Validator.NotValid);
        if (mail.Text.Length > MaxText || mail.Text.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))) v.Fail("text", Validator.NotValid);
        if (mail.InReplyTo is { } r && (HasControl(r) || r.Length > 998)) v.Fail("subject", Validator.NotValid);
        if (mail.References is { } all && (all.Count > ThreadIds.Most || all.Any(id => !ThreadIds.IsId(id)))) v.Fail("subject", Validator.NotValid);
        if (mail.Files.Count > MaxFiles || mail.Files.Sum(f => (long)f.Data.Length) > MaxFileBytes || mail.Files.Any(f => HasControl(f.Name) || HasControl(f.ContentType) || f.Name.Length is 0 or > 200)) v.Fail("files", Validator.NotValid);
        return v;
    }

    private static void Addresses(Validator v, string field, IReadOnlyList<string> list)
    {
        foreach (var a in list) if (!IsRecipient(a)) { v.Fail(field, Validator.NotValid); return; }
    }

    /// <summary>One recipient: a bare address, or "Name &lt;address&gt;" as MailKit writes it; never two, no control character, and no name that holds another address (the reading of such a line is lenient, and one of the two would silently get nothing).</summary>
    public static bool IsRecipient(string recipient) =>
        !recipient.Contains('<') ? IsAddress(recipient) : !HasControl(recipient) && recipient.Length <= 600 && MailboxAddress.TryParse(recipient, out var one) && IsAddress(one.Address) && Ats(recipient) == AtsOf(one);

    private static int Ats(string s) => s.Count(c => c == '@');

    // the "@" a mailbox accounts for: its address, and its name when that is only the address once more
    private static int AtsOf(MailboxAddress m) => string.Equals(m.Name, m.Address, StringComparison.OrdinalIgnoreCase) ? 2 : 1;

    public static bool HasControl(string s) => s.Any(char.IsControl);

    /// <summary>One @, text on both sides, no blank, no control character, no angle bracket or comma.</summary>
    public static bool IsAddress(string a)
    {
        if (a.Length is 0 or > 254 || a.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '<' or '>' or ',' or ';')) return false;
        var at = a.IndexOf('@');
        return at > 0 && at == a.LastIndexOf('@') && at < a.Length - 1;
    }

    /// <summary>
    /// The recipients of a line: bare addresses separated by comma, semicolon or blank; a line with names ("Lena Muster &lt;lena@example.com&gt;, …") is read by MailKit's own address list and each is written again the way MailKit
    /// writes it. A line MailKit cannot read stays one entry, which the check refuses; so does a line of which MailKit's reading does not account for every address (a second address in front of a name, a name that holds one).
    /// </summary>
    public static List<string> Split(string? line)
    {
        var text = (line ?? "").Trim();
        if (!text.Contains('<')) return text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!InternetAddressList.TryParse(text, out var list) || !list.All(a => a is MailboxAddress)) return [text];
        var read = list.Mailboxes.ToList();
        return read.Sum(AtsOf) == Ats(text) && read.All(m => IsRecipient(Write(m))) ? [.. read.Select(Write)] : [text];
    }

    /// <summary>A recipient with the name when one is known: MailKit quotes what a name holds, so a stranger's name stays a name.</summary>
    public static string Recipient(string? name, string address)
    {
        var clean = new string([.. (name ?? "").Where(c => !char.IsControl(c))]).Trim();
        if (clean.Length > 100) clean = clean[..(char.IsHighSurrogate(clean[99]) ? 99 : 100)];
        // a name that holds an address (also one in MIME's encoded words) is left out: the person sees the address the mail really goes to
        return clean.Length == 0 || clean.Contains('@') || clean.Contains("=?", StringComparison.Ordinal) ? address : Write(new MailboxAddress(clean, address));
    }

    // MailKit quotes every name; one of letters, digits, blanks, hyphens and apostrophes needs none and is written as the person knows it
    private static string Write(MailboxAddress m) =>
        string.IsNullOrEmpty(m.Name) ? m.Address
        : m.Name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '\'') && m.Name.Trim() == m.Name ? m.Name + " <" + m.Address + ">"
        : m.ToString();

    /// <summary>The address of a From line: <c>Anna &lt;anna@example.com&gt;</c> gives <c>anna@example.com</c>.</summary>
    public static string AddressOf(string from)
    {
        var open = from.LastIndexOf('<');
        var close = from.LastIndexOf('>');
        return (open >= 0 && close > open ? from[(open + 1)..close] : from).Trim();
    }
}
