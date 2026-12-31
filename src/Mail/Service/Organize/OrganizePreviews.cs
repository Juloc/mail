using System.Globalization;
using System.Text;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Organize;

// F2: what the person sees before one press on trash_mail or delete_forever (DECISIONS 3, 34): the mailbox and every mail of the call, named by the same ids the run takes, whatever the folder's numbers are by then.
// The heads come from the cache, and from the mailbox for a mail or folder it does not keep (All Mail). A preview refuses the same way a run does (not the caller's, not there, the wrong folder).

/// <summary>What one approval is about: the sentence, the mailbox and one short line per mail (date, sender, subject).</summary>
public sealed record SelectionPreview(string Action, string Mailbox, IReadOnlyList<string> Mails)
{
    /// <summary>How many mails go on the server now, every copy counted, and how many of the named ones are there. The question on a page says these; the AI's card says them in <see cref="Action"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Going { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int Listed { get; init; }
}

internal static class SelectionPreviews
{
    // a card shows under 8000 characters and every mail must stand on it, so the lines share the room: about 70 characters each for 100 mails, up to 200 for a few
    private const int Room = 7000, MaxLine = 200;

    public static async ValueTask<Result<SelectionPreview>> BuildAsync(IServiceProvider services, ISqlRead sql, Guid owner, MailSelection input, Func<string, Error?> refuse, Func<int, string> action, CancellationToken ct)
    {
        var prepared = await Organizer.PrepareAsync(services, sql, owner, input, ct);
        if (!prepared.Ok) return prepared.Error!;
        await using var p = prepared.Value;
        if (refuse(p.Role) is { } no) return no;
        var mails = (await sql.QueryAsync("select gmail_id, from_text, subject, date from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and gmail_id = any($4)",
            static r => (Id: r.GetString(0), From: r.GetString(1), Subject: r.GetString(2), Date: r.GetFieldValue<DateTimeOffset>(3)), ct, owner, p.Account.Id, p.Folder, p.Ids)).DistinctBy(m => m.Id).ToList();
        string[] unknown = [.. p.Ids.Except(mails.Select(m => m.Id), StringComparer.Ordinal)];
        // the mailbox says what would go now: a folder may hold one mail more than once, and every copy goes
        var asked = await MailAccess.LiveAsync<Lying>(async token =>
        {
            try
            {
                if (await p.ServerAsync(token) is not { } server) return MailAccess.NotConnected;
                var found = await server.FindAsync(p.Folder, p.Ids, token);
                uint[] unread = [.. unknown.Where(found.ContainsKey).Select(i => found[i][0]).Order()];
                return new Lying(found, unread.Length == 0 ? [] : await server.HeadersOfAsync(p.Folder, unread, token));
            }
            catch (MailServerException) { return Organizer.ServerFailed; }
        }, ct);
        if (!asked.Ok) return asked.Error!;
        var there = asked.Value.Found;
        services.GetRequiredService<Questions>().Say(owner, p.Account.Id, p.Folder, there);
        mails.AddRange(asked.Value.Heads.Select(h => (Id: h.GmailId, h.From, h.Subject, h.Date)));
        if (mails.Count == 0) return Error.NotFound("mail.not_found", "These mails are not in this folder any more.");
        var mailbox = p.Account.Address;
        var each = Math.Min(MaxLine, (Room - mailbox.Length) / p.Ids.Length);
        var lines = mails.OrderByDescending(m => m.Date).Select(m => Line(m.Date, m.From, m.Subject, each)).ToList();
        for (var i = mails.Count; i < p.Ids.Length; i++) lines.Add("(a mail that is not in this folder any more)");
        var further = Organizer.Copies(there, there.Keys);
        var sentence = action(p.Ids.Length + further) + (further > 0 ? " Some of the listed mails lie there more than once: every copy goes." : "");
        return new SelectionPreview(sentence, mailbox, lines) { Going = there.Count + further, Listed = there.Count };
    }

    private sealed record Lying(IReadOnlyDictionary<string, IReadOnlyList<uint>> Found, IReadOnlyList<MailHeader> Heads);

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
            static n => $"Move exactly these {n} mails to the trash. Nothing else is moved. Gmail takes their labels off: Undo puts them back for one day, after that they only come back into the inbox.", c.Ct);
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewDeleteForever(IServiceProvider services, OrganizeSwitches switches) : Service<MailSelection, SelectionPreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(MailSelection input) => input.Check();

    protected override ValueTask<Result<SelectionPreview>> Run(Call<MailSelection> c) => !switches.DeleteForever
        ? ValueTask.FromResult<Result<SelectionPreview>>(Organizer.DeleteOff)
        : SelectionPreviews.BuildAsync(services, c.Sql, c.UserId, c.In, static role => role != "trash" ? Organizer.NotInTrash : null,
            static n => $"Delete exactly these {n} mails of the trash for good. This cannot be taken back.", c.Ct);
}
