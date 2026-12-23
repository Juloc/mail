using System.Globalization;
using System.Net;
using System.Text;
using Base.Core;
using Base.Ui;
using Mail.Places;
using Mail.Data.Mailbox;
using Mail.Reading;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Compose;

/// <summary>
/// What a mail to be written starts with (from the account of the mail answered, else the first by name; the accounts to choose from come along): nothing, or the answer to a mail, its forward, or an opened draft, filled from
/// the mail read with <c>markSeen: false</c> (opening it does not mark it). Reply: the sender, "Re: " and the quoted text; reply to all adds the other recipients as Cc and leaves the person's own address out; a Reply-To that
/// is not the sender takes the sender's place, and the draft says so. A mail the person wrote (it lies in the sent folder) is answered to whom it went; forward: "Fwd: " and the quoted text, with the files of the mail.
/// Only the caller's own accounts and mails are looked at.
/// </summary>
public static class Drafting
{
    private const int MaxQuote = 20_000;

    public static async ValueTask<Result<ComposeDraft>> ReadAsync(IServiceProvider services, Guid owner, ComposeRequest request, CancellationToken ct)
    {
        var store = services.GetService<AccountStore>();
        var from = await ComposeAccounts.PickAsync(store, owner, request.AccountId, ct);
        if (!from.Ok) return from.Error!;
        var choices = (await store!.ListAsync(owner, ct)).Select(a => new FromChoice(a.Id, a.Name.Length == 0 ? a.Address : a.Name + " · " + a.Address)).ToList();
        if (request.Mode == ComposeRequest.New) return new ComposeDraft([], [], "", "", null, choices, from.Value.Id);
        if (services.GetService<IMailServerFactory>() is null) return ComposeAccounts.NotConnected;
        await using var server = await Mail.Tools.MailAccess.OpenAsync(services, owner, from.Value.Id, ct);
        if (server is null) return ComposeAccounts.NotConnected;
        MailBody body;
        IReadOnlyList<string> bcc = [];
        var own = false;          // the person wrote it: it lies in the sent folder
        List<(string Name, string Type, long Size, Func<CancellationToken, Task<byte[]?>> Read)> files = [];          // what goes along with a forward or a draft
        if (request.MailId is { Length: > 0 } mailId)
        {
            // by the lasting id, as the reading page names a mail: never by a remembered number (DECISIONS 36)
            if (!ConversationQuery.IsId(mailId) || services.GetService<NpgsqlDataSource>() is not { } db || await CachedMail.OfAsync(db, owner, from.Value.Id, mailId, ct) is not { } cached) return NotFound;
            var where = CachedMail.RefOf(cached.Copies, mailId);
            IReadOnlyList<ThreadMail> read;
            try { read = await server.ReadThreadAsync([where], ct); }
            catch (MailServerException e) { return ReadConversation.Failed(e); }
            if (read.Count == 0) return NotFound;
            var mail = read[0];
            own = mail.Sent || CachedMail.SentOf(cached.Copies).Contains(mailId);
            var framed = MailShape.NeedsFrame(mail.Text, mail.Html);
            foreach (var f in mail.Files.Where(f => !framed || !f.Inline))
                files.Add((f.Name, f.ContentType, f.Size, async c => (await server.FileAsync(where, f.PartId, c))?.Data));
            body = new MailBody(mail.Header, mail.To, mail.Cc, MailShape.TextOf(mail).Text, null, [], mail.ReplyTo, mail.MessageId, mail.References, mail.InReplyTo);
            bcc = mail.Bcc ?? [];
        }
        else
        {
            if (request.Mode == ComposeRequest.Draft) return NotFound;
            try { body = await server.BodyAsync(request.FolderId!, request.Uid, markSeen: false, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { return NotFound; }

            // the page names the mail by its number: when Mail's copy knows another mail under it than the server does (a folder with new numbers), no answer is written to the wrong person (DECISIONS 36)
            var known = await store.CachedGmailIdAsync(owner, from.Value.Id, request.FolderId!, request.Uid, ct);
            if (known is { Length: > 0 } && known != body.Header.GmailId) return NotFound;
            foreach (var a in body.Attachments)
                files.Add((a.Name, a.ContentType, a.Size, async c =>
                {
                    await using var stream = await server.AttachmentAsync(request.FolderId!, request.Uid, a.PartId, c);
                    var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, c);
                    return buffer.ToArray();
                }));
        }

        var draftMode = request.Mode == ComposeRequest.Draft;
        var goes = request.Mode == ComposeRequest.Forward || draftMode ? Fitting(files) : [];
        var leftOut = request.Mode == ComposeRequest.Forward || draftMode ? files.Count - goes.Count : 0;
        List<OutgoingFile> contents = [];
        if (request.WithFiles)
        {
            long total = 0;
            foreach (var f in goes)
            {
                byte[]? data;
                try { data = await f.Read(ct); }
                catch (MailServerException e) { return ReadConversation.Failed(e); }
                if (data is null || (total += data.Length) > ComposeChecks.MaxFileBytes) return Error.Conflict("mail.files_unread", "A file of the mail could not be read.");
                contents.Add(new OutgoingFile(CleanName(f.Name), string.IsNullOrWhiteSpace(f.Type) ? "application/octet-stream" : f.Type, data));
            }
        }
        string[] names = [.. goes.Select(f => CleanName(f.Name))];
        long[] sizes = [.. goes.Select(f => f.Size)];

        var subject = body.Header.Subject;
        // a draft opened again keeps what it answers
        if (draftMode)
            return new ComposeDraft([.. body.To.Select(Named)], [.. body.Cc.Select(Named)], subject, body.Text ?? "", ThreadIds.Clean(body.InReplyTo), choices, from.Value.Id, LeftOut: leftOut) { Bcc = [.. bcc.Select(Named)], FileNames = names, FileSizes = sizes, Files = contents, DraftId = request.MailId!, References = ThreadIds.Cut(body.References) };
        var quote = Quote(body, request.Words, request.Zone);
        if (request.Mode == ComposeRequest.Forward) return new ComposeDraft([], [], Prefix("Fwd: ", subject), "\n\n" + quote, null, choices, from.Value.Id, LeftOut: leftOut) { FileNames = names, FileSizes = sizes, Files = contents };

        var (to, cc, instead) = Recipients(body, own, request.Mode == ComposeRequest.ReplyAll, from.Value.Address);
        // a mail without In-Reply-To in its references is answered with what it named itself
        var (answered, references) = ThreadIds.Reply(body.MessageId, body.References is { Count: > 0 } so ? so : ThreadIds.Clean(body.InReplyTo) is { } one ? [one] : []);
        return new ComposeDraft(to, cc, Prefix("Re: ", subject), "\n\n" + quote, answered, choices, from.Value.Id, instead) { References = references };
    }

    // a line of a mail ("Name <address>", the name not quoted) as a recipient: the name is taken apart from the address and written again by MailKit
    private static string Named(string line)
    {
        var address = ComposeChecks.AddressOf(line);
        return line.Contains('<') ? ComposeChecks.Recipient(SenderName.Of(line), address) : address;
    }

    // the first files that fit into a mail, by the sizes the server names (they are counted again when read)
    private static List<(string Name, string Type, long Size, Func<CancellationToken, Task<byte[]?>> Read)> Fitting(List<(string Name, string Type, long Size, Func<CancellationToken, Task<byte[]?>> Read)> files)
    {
        var fits = new List<(string Name, string Type, long Size, Func<CancellationToken, Task<byte[]?>> Read)>();
        long total = 0;
        foreach (var f in files)
        {
            if (fits.Count == ComposeChecks.MaxFiles || total + f.Size > ComposeChecks.MaxFileBytes) continue;
            total += f.Size;
            fits.Add(f);
        }
        return fits;
    }

    /// <summary>The name of a file without a path or a control character, at most 200 characters.</summary>
    public static string CleanName(string? name)
    {
        var n = new string([.. Path.GetFileName(name ?? "").Where(ch => !char.IsControl(ch))]).Trim();
        return n.Length == 0 ? "file" : n.Length > 200 ? n[..200] : n;
    }

    /// <summary>Whom a reply goes to, and the sender it does not go to when the mail's Reply-To names someone else.</summary>
    private static (List<string> To, List<string> Cc, string? InsteadOf) Recipients(MailBody body, bool own, bool all, string mine)
    {
        bool Mine(string a) => string.Equals(ComposeChecks.AddressOf(a), mine, StringComparison.OrdinalIgnoreCase);

        // only what is one address: a crafted line must not fall apart into several in the form; with its name when the mail gives one
        static List<string> Addresses(IEnumerable<string> lines) =>
            [.. lines.Where(l => ComposeChecks.IsAddress(ComposeChecks.AddressOf(l))).DistinctBy(ComposeChecks.AddressOf, StringComparer.OrdinalIgnoreCase).Take(ComposeChecks.MaxRecipients).Select(Named)];

        // whether the address of a recipient is one of these
        static bool Has(IEnumerable<string> list, string recipient) => list.Any(x => string.Equals(ComposeChecks.AddressOf(x), ComposeChecks.AddressOf(recipient), StringComparison.OrdinalIgnoreCase));

        // answering a mail the person wrote (the newest of a conversation is often their own) goes to whom it went, not to themselves
        if (own)
        {
            var went = Addresses(body.To).Where(a => !Mine(a)).ToList();
            var copy = all ? Addresses(body.Cc).Where(a => !Mine(a) && !Has(went, a)).ToList() : [];
            if (went.Count > 0) return (went, copy, null);
            if (copy.Count > 0) return (copy, [], null);
        }

        var sender = ComposeChecks.AddressOf(body.Header.From);
        var asked = Addresses(body.ReplyTo ?? []);
        var elsewhere = !own && asked.Count > 0 && !(asked.Count == 1 && string.Equals(ComposeChecks.AddressOf(asked[0]), sender, StringComparison.OrdinalIgnoreCase));
        var to = elsewhere ? asked : Addresses([body.Header.From]);
        var instead = elsewhere ? sender : null;
        if (!all) return (to, [], instead);

        var others = Addresses(body.To.Concat(body.Cc)).Where(a => !Mine(a) && !Has(to, a) && !string.Equals(ComposeChecks.AddressOf(a), sender, StringComparison.OrdinalIgnoreCase)).ToList();
        var first = to.Where(a => !Mine(a)).ToList();
        if (first.Count > 0) return (first, others, instead);
        return others.Count > 0 ? (others, [], instead) : (to, [], instead);          // a note to oneself alone still has somewhere to go
    }

    private static Error NotFound => Error.NotFound("mail.not_found", "The mail was not found.");

    private static string Prefix(string prefix, string subject) => subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject : prefix + subject;

    /// <summary>The line over the quoted text: "Am 22.12.2026 um 14:30 schrieb Lena Muster:", in the person's language and time.</summary>
    public static string QuoteLine(TextSet? words, TimeZoneInfo? zone, DateTimeOffset date, string from)
    {
        var local = TimeZoneInfo.ConvertTime(date, zone ?? TimeZoneInfo.Utc);
        string Text(string key, string fallback) => words is null ? fallback : WebUtility.HtmlDecode(Encoding.UTF8.GetString(words.Get(key)));
        return Text("compose.quote_line", "Am {date} um {time} schrieb {name}:")
            .Replace("{date}", local.ToString(Text("compose.quote_date", "dd.MM.yyyy"), CultureInfo.InvariantCulture))
            .Replace("{time}", local.ToString("HH:mm", CultureInfo.InvariantCulture))
            .Replace("{name}", CleanLine(SenderName.Of(from)));
    }

    // a name is a stranger's words: no line break of theirs starts a line of the quote
    private static string CleanLine(string s) => new([.. s.Where(ch => !char.IsControl(ch))]);

    private static string Quote(MailBody body, TextSet? words, TimeZoneInfo? zone)
    {
        var text = body.Text ?? "";
        if (text.Length > MaxQuote) text = text[..MaxQuote];
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l);
        return QuoteLine(words, zone, body.Header.Date, body.Header.From) + "\n" + string.Join('\n', lines);
    }
}
