using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;

namespace Mail.Tools;

// Slice C: the AI's free reads (DECISIONS 2, 8). They only look: the mailbox is opened through the factory, a body is always read with markSeen: false,
// and no answer carries the bytes of an attachment, only its name, type and size.

/// <summary>One mail as a list shows it: no text beyond the short snippet.</summary>
public sealed record MailSummary(string Folder, uint Uid, string Thread, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments)
{
    public static MailSummary Of(MailHeader h) => new(h.FolderId, h.Uid, h.ThreadId, h.From, h.Subject, h.Date, h.Snippet, h.Seen, h.Starred, h.HasAttachments);
}

/// <param name="Next">The highest UID of this answer (or the UID asked for when it is empty): pass it as <c>since</c> to get only newer mail.</param>
public sealed record MailList(IReadOnlyList<MailSummary> Mails, uint Next);

public sealed record FolderList(IReadOnlyList<MailFolder> Folders);

/// <summary>Where the mailbox's folders are asked for: no input.</summary>
[Tool(Main = true)]
public sealed class ListFolders(IServiceProvider services) : Service<None, FolderList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<FolderList>> Run(Call<None> c)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server) return new FolderList(await server.FoldersAsync(c.Ct));
    }
}

/// <param name="Folder">The folder's id as list_folders gives it, for example INBOX.</param>
/// <param name="Since">Only mail with a UID above this one; 0 for the newest of the folder from the start.</param>
/// <param name="Max">How many at most, 1 to 50.</param>
public sealed record ListMailInput(string Folder = "INBOX", uint Since = 0, int Max = 20)
{
    public const int Limit = 50;
}

[Tool(Main = true)]
public sealed class ListMail(IServiceProvider services) : Service<ListMailInput, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(ListMailInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        v.Int("max", input.Max, 1, ListMailInput.Limit);
        return v.Error;
    }

    protected override async ValueTask<Result<MailList>> Run(Call<ListMailInput> c)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var headers = await server.HeadersAsync(c.In.Folder.Trim(), c.In.Since, c.In.Max, c.Ct);
            return new MailList([.. headers.Take(c.In.Max).Select(MailSummary.Of)], headers.Count == 0 ? c.In.Since : headers.Max(h => h.Uid));
        }
    }
}

/// <param name="Query">Gmail's own search language, for example <c>from:anna after:2026/12/01 has:attachment</c>.</param>
/// <param name="Max">How many at most, 1 to 50.</param>
public sealed record SearchMailInput(string Query, int Max = 20);

[Tool(Main = true)]
public sealed class SearchMail(IServiceProvider services) : Service<SearchMailInput, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(SearchMailInput input)
    {
        var v = new Validator();
        v.Text("query", input.Query, 500);
        v.Int("max", input.Max, 1, ListMailInput.Limit);
        return v.Error;
    }

    protected override async ValueTask<Result<MailList>> Run(Call<SearchMailInput> c)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var headers = await server.SearchAsync(c.In.Query.Trim(), c.In.Max, c.Ct);
            return new MailList([.. headers.Take(c.In.Max).Select(MailSummary.Of)], 0);
        }
    }
}

/// <param name="Folder">The folder's id, as list_mail and search_mail give it.</param>
/// <param name="Uid">The mail's UID in that folder.</param>
public sealed record ReadMailInput(string Folder, uint Uid);

public sealed record AttachmentInfo(string Name, string ContentType, long Size);

/// <summary>A whole mail for a model: headers, recipients, the text, and the attachments by name and size (never their bytes).</summary>
public sealed record MailContent(MailSummary Mail, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Text, bool TextCut, IReadOnlyList<AttachmentInfo> Attachments);

/// <summary>Reads one mail. It never marks the mail as read (DECISIONS 8): the body is asked for with <c>markSeen: false</c>.</summary>
[Tool(Main = true)]
public sealed class ReadMail(IServiceProvider services) : Service<ReadMailInput, MailContent>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(ReadMailInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        if (input.Uid == 0) v.Fail("uid", Validator.Required);
        return v.Error;
    }

    protected override async ValueTask<Result<MailContent>> Run(Call<ReadMailInput> c)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var folder = c.In.Folder.Trim();
            if (await MailAccess.FindAsync(server, folder, c.In.Uid, c.Ct) is null) return Error.NotFound("mail.not_found", "No such mail.");
            var body = await server.BodyAsync(folder, c.In.Uid, markSeen: false, c.Ct);
            var (text, cut) = MailAccess.PlainText(body);
            return new MailContent(MailSummary.Of(body.Header), body.To, body.Cc, text, cut, [.. body.Attachments.Select(a => new AttachmentInfo(a.Name, a.ContentType, a.Size))]);
        }
    }
}
