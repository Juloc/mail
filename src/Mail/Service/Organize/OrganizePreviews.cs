using System.Globalization;
using System.Text;
using Base.Core;
using Base.Data;
using Base.Service;

namespace Mail.Organize;

// F2: what the person sees before one press on trash_mail or delete_forever (DECISIONS 3, 34): the mailbox and every mail of the call, from the cache. The run finds exactly these mails by their mail id.
// A preview refuses the same way a run does (not the caller's, not there, the wrong folder).

/// <summary>What one approval is about: the sentence, the mailbox and one short line per mail (date, sender, subject).</summary>
public sealed record SelectionPreview(string Action, string Mailbox, IReadOnlyList<string> Mails);

internal static class SelectionPreviews
{
    // a card shows under 8000 characters and every mail must stand on it, so the lines share the room: about 70 characters each for 100 mails, up to 200 for a few
    private const int Room = 7300, MaxLine = 200;

    public static async ValueTask<Result<SelectionPreview>> BuildAsync(IServiceProvider services, ISqlRead sql, Guid owner, MailSelection input, Func<string, Error?> refuse, Func<int, string> action, CancellationToken ct)
    {
        var p = await Organizer.PrepareAsync(services, sql, owner, input, ct);
        if (!p.Ok) return p.Error!;
        if (refuse(p.Value.Role) is { } no) return no;
        var mails = await sql.QueryAsync("select from_text, subject, date from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4) order by date desc, uid desc",
            static r => (From: r.GetString(0), Subject: r.GetString(1), Date: r.GetFieldValue<DateTimeOffset>(2)), ct, owner, p.Value.Account.Id, p.Value.Folder, p.Value.Mails.Select(m => (long)m.Uid).ToArray());
        var mailbox = p.Value.Account.Address;
        var each = Math.Min(MaxLine, (Room - mailbox.Length) / mails.Count);
        return new SelectionPreview(action(mails.Count), mailbox, [.. mails.Select(m => Line(m.Date, m.From, m.Subject, each))]);
    }

    private static string Line(DateTimeOffset date, string from, string subject, int length)
    {
        from = Plain(from);
        subject = Plain(subject);
        if (subject.Length == 0) subject = "(no subject)";
        var room = length - 14;                                                                  // the date and the two separators
        var sender = Cut(from, Math.Max(room * 2 / 5, room - subject.Length));
        return $"{date.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {sender} | {Cut(subject, room - sender.Length)}";
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // text from outside as it counts in the answer: nothing that JSON writes longer than one character (quotes, backslashes, line breaks, emoji) and no invisible marks that could turn a line around
    private static string Plain(string s)
    {
        var b = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            switch (char.GetUnicodeCategory(ch))
            {
                case UnicodeCategory.Surrogate or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned: break;
                case UnicodeCategory.Control or UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator: b.Append(' '); break;
                default: b.Append(ch == '"' ? '\'' : ch == '\\' ? '/' : ch); break;
            }
        }
        return b.ToString().Trim();
    }
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewTrashMail(IServiceProvider services) : Service<MailSelection, SelectionPreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override ValueTask<Result<SelectionPreview>> Run(Call<MailSelection> c) =>
        SelectionPreviews.BuildAsync(services, c.Sql, c.UserId, c.In, static role => role == "trash" ? Organizer.InTrash : null,
            static n => $"Move exactly these {n} mails to the trash. Nothing else is moved.", c.Ct);
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewDeleteForever(IServiceProvider services) : Service<MailSelection, SelectionPreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override ValueTask<Result<SelectionPreview>> Run(Call<MailSelection> c) =>
        SelectionPreviews.BuildAsync(services, c.Sql, c.UserId, c.In, static role => role != "trash" ? Organizer.NotInTrash : null,
            static n => $"Delete exactly these {n} mails of the trash for good. This cannot be taken back.", c.Ct);
}
