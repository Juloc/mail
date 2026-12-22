using System.Text.RegularExpressions;
using MailKit;
using MimeKit;

namespace Mail.Data.Mailbox;

// The reading page's part of the server: whole conversations without their attachments, and one file for a download. Everything is read-only (the folders are opened with EXAMINE).
public sealed partial class MailKitServer
{
    /// <summary>A text or HTML part larger than this (as it is sent) is not read.</summary>
    public const int MaxPartBytes = 5 * 1024 * 1024;

    /// <summary>The pictures of one mail that its HTML shows, together.</summary>
    public const int MaxPictureBytes = 2 * 1024 * 1024;

    private static readonly string[] PictureTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];

    [GeneratedRegex(@"cid:([^""'<>\s()]{1,250})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex ContentIds();

    /// <summary>What a conversation is read with: the head and the structure, no preview (that would read text).</summary>
    private MessageSummaryItems ReadItems()
    {
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size
            | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate;
        if (_gmail) items |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId;
        if (_objectId) items |= MessageSummaryItems.EmailId | MessageSummaryItems.ThreadId;
        return items;
    }

    /// <summary>Gmail keeps every mail but trash and spam under all mail, also an archived one without a label, and knows its conversation there. At most the newest 500; drafts are left out.</summary>
    public Task<IReadOnlyList<ThreadMember>> ThreadMembersAsync(string threadId, CancellationToken ct) => Guard<IReadOnlyList<ThreadMember>>(async () =>
    {
        if (!_gmail || !ulong.TryParse(threadId, NumberStyles.None, CultureInfo.InvariantCulture, out var thread)) return [];
        if ((await AllFoldersAsync(ct)).FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == "all") is not { } all) return [];
        var home = await OpenAsync(all.FullName, FolderAccess.ReadOnly, ct);
        var found = await home.SearchAsync(SearchQuery.GMailThreadId(thread).And(SearchQuery.NotDraft), ct);
        if (found.Count == 0) return [];
        var newest = found.OrderByDescending(u => u.Id).Take(500).ToList();
        var heads = await home.FetchAsync(newest, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailMessageId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate), ct);
        return [.. heads.Where(h => h.GMailMessageId is not null).Select(h => new ThreadMember(h.GMailMessageId!.Value.ToString(CultureInfo.InvariantCulture), ToHeader(all.FullName, h).Date))];
    });

    public Task<IReadOnlyList<ThreadMail>> ReadThreadAsync(IReadOnlyList<ThreadRef> mails, CancellationToken ct) => Guard<IReadOnlyList<ThreadMail>>(async () =>
    {
        var result = new List<ThreadMail>();
        await LocateAsync(mails, async (folder, summary) => result.Add(await PartsAsync(folder, summary, ct)), ct);
        return result;
    });

    public Task<MailFile?> FileAsync(ThreadRef mail, string partId, CancellationToken ct) => Guard<MailFile?>(async () =>
    {
        MailFile? file = null;
        await LocateAsync([mail], async (folder, summary) =>
        {
            var (part, found) = FilesOf(summary, []).FirstOrDefault(x => x.File.PartId == partId);
            if (part is not null) file = new MailFile(found.Name, found.ContentType, await BytesAsync(folder, summary.UniqueId, part, ct));
        }, ct);
        return file;
    });

    /// <summary>
    /// What <see cref="ReadThreadAsync"/> reads of one mail once it has found it, here for the mail that stands at this UID (read-only). Public for the test against a real server without lasting ids; the page never asks by a number.
    /// </summary>
    public Task<ThreadMail?> ReadAtAsync(string folderId, uint uid, CancellationToken ct) => Guard<ThreadMail?>(async () =>
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        var summary = (await f.FetchAsync(new List<UniqueId> { new(uid) }, new FetchRequest(ReadItems()), ct)).FirstOrDefault();
        return summary is null ? null : await PartsAsync(f, summary, ct);
    });

    /// <summary>
    /// Finds each mail by its lasting id and hands it to <paramref name="take"/> with its folder open: first in the folder it was seen in (the remembered UID only counts when it still carries the id, else the folder is searched),
    /// then in all mail (it may have been moved since). A mail without an id is never looked for; a mail that is nowhere is left out.
    /// </summary>
    private async Task LocateAsync(IReadOnlyList<ThreadRef> mails, Func<IMailFolder, IMessageSummary, Task> take, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var group in mails.Where(m => m.GmailId.Length > 0).DistinctBy(m => m.GmailId).GroupBy(m => m.FolderId))
        {
            if (group.Key.Length == 0) { missing.AddRange(group.Select(m => m.GmailId)); continue; }
            var found = new HashSet<string>(StringComparer.Ordinal);
            try { await InFolderAsync(group.Key, [.. group], found, take, ct); }
            catch (FolderNotFoundException) { }
            missing.AddRange(group.Select(m => m.GmailId).Where(id => !found.Contains(id)));
        }
        if (missing.Count == 0) return;
        var all = (await AllFoldersAsync(ct)).FirstOrDefault(f => _roles!.GetValueOrDefault(f.FullName) == "all");
        if (all is not null) await InFolderAsync(all.FullName, [.. missing.Select(id => new ThreadRef(all.FullName, 0, id))], new HashSet<string>(StringComparer.Ordinal), take, ct);
    }

    private async Task InFolderAsync(string folderId, IReadOnlyList<ThreadRef> mails, HashSet<string> found, Func<IMailFolder, IMessageSummary, Task> take, CancellationToken ct)
    {
        var f = await OpenAsync(folderId, FolderAccess.ReadOnly, ct);
        if (f.Count == 0) return;
        var summaries = new List<IMessageSummary>();
        var hints = mails.Where(m => m.Uid > 0).Select(m => new UniqueId(m.Uid)).ToList();
        if (hints.Count > 0)
            foreach (var s in await f.FetchAsync(hints, new FetchRequest(ReadItems()), ct))
                if (mails.Any(m => m.Uid == s.UniqueId.Id && m.GmailId == IdOf(s)) && found.Add(IdOf(s))) summaries.Add(s);
        var rest = mails.Select(m => m.GmailId).Where(id => !found.Contains(id)).ToList();
        if (rest.Count > 0 && await FindAsync(folderId, rest, ct) is { Count: > 0 } now)
            foreach (var s in await f.FetchAsync(now.Values.Select(u => new UniqueId(u)).ToList(), new FetchRequest(ReadItems()), ct))
                if (rest.Contains(IdOf(s)) && found.Add(IdOf(s))) summaries.Add(s);
        foreach (var s in summaries) await take(f, s);
    }

    private async Task<ThreadMail> PartsAsync(IMailFolder f, IMessageSummary s, CancellationToken ct)
    {
        BodyPartText? textPart = s.TextBody, htmlPart = s.HtmlBody;
        var tooBig = textPart?.Octets > MaxPartBytes || htmlPart?.Octets > MaxPartBytes;
        var text = await TextOfAsync(f, s.UniqueId, textPart, ct);
        var html = await TextOfAsync(f, s.UniqueId, htmlPart, ct);
        HashSet<string> named = html is null ? [] : ContentIds().Matches(html).Select(m => Uri.UnescapeDataString(m.Groups[1].Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = FilesOf(s, named).ToList();

        var pictures = new List<InlinePicture>();
        long used = 0;
        foreach (var (part, file) in files.Where(x => x.File.Inline))
        {
            if (used + file.Size > MaxPictureBytes) continue;
            var data = await BytesAsync(f, s.UniqueId, part, ct);
            used += data.Length;
            pictures.Add(new InlinePicture(Cid(part), file.ContentType, data));
        }
        var env = s.Envelope;
        return new ThreadMail(ToHeader(f.FullName, s), env?.To.Mailboxes.Select(Address).ToList() ?? [], env?.Cc.Mailboxes.Select(Address).ToList() ?? [],
            text, html, [.. files.Select(x => x.File)], pictures, tooBig);
    }

    private static async Task<string?> TextOfAsync(IMailFolder f, UniqueId uid, BodyPartText? part, CancellationToken ct) =>
        part is not null && part.Octets <= MaxPartBytes && await f.GetBodyPartAsync(uid, part, ct) is TextPart text ? text.Text : null;

    private static async Task<byte[]> BytesAsync(IMailFolder f, UniqueId uid, BodyPartBasic part, CancellationToken ct)
    {
        var entity = await f.GetBodyPartAsync(uid, part, ct);
        using var data = new MemoryStream();
        if (entity is MimePart { Content: { } content }) await content.DecodeToAsync(data, ct);
        else if (entity is MessagePart { Message: { } message }) await message.WriteToAsync(data, ct);
        else await entity.WriteToAsync(data, ct);
        return data.ToArray();
    }

    private static string Cid(BodyPartBasic part) => (part.ContentId ?? "").Trim().Trim('<', '>');

    /// <summary>The parts of a mail that carry content, in their order; an attached mail is one part.</summary>
    private static IEnumerable<BodyPartBasic> Leaves(BodyPart? part) => part switch
    {
        BodyPartMultipart many => many.BodyParts.SelectMany(Leaves),
        BodyPartBasic one => [one],
        _ => [],
    };

    /// <summary>The files of a mail: everything that is not the text or HTML shown, when it says it is an attachment, has a name or is no plain or HTML text.</summary>
    private static IEnumerable<(BodyPartBasic Part, ThreadFile File)> FilesOf(IMessageSummary s, HashSet<string> named)
    {
        string? text = s.TextBody?.PartSpecifier, html = s.HtmlBody?.PartSpecifier;
        foreach (var p in Leaves(s.Body))
        {
            if (p.PartSpecifier == text || p.PartSpecifier == html) continue;
            var type = p.ContentType.MimeType.ToLowerInvariant();
            var name = p.FileName ?? p.ContentType.Name;
            if (!p.IsAttachment && string.IsNullOrWhiteSpace(name) && type is "text/plain" or "text/html") continue;
            var size = string.Equals(p.ContentTransferEncoding, "base64", StringComparison.OrdinalIgnoreCase) ? p.Octets * 57L / 78 : p.Octets;
            var inline = PictureTypes.Contains(type) && Cid(p) is { Length: > 0 } cid && named.Contains(cid);
            yield return (p, new ThreadFile(p.PartSpecifier, !string.IsNullOrWhiteSpace(name) ? name : p is BodyPartMessage ? "message.eml" : "attachment", type, size, inline));
        }
    }
}
