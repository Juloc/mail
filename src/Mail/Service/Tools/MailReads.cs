using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;

namespace Mail.Tools;

// Slice C: the AI's free reads (DECISIONS 2, 8). They only look: the mailbox is opened through the factory, a body is always read with markSeen: false,
// and no answer carries the bytes of an attachment, only its name, type and size.

/// <summary>One mail as a list shows it: no text beyond the short snippet. A mail is identified by <paramref name="Account"/> (its address) + <paramref name="Folder"/> + <paramref name="Uid"/>.</summary>
public sealed record MailSummary(string Account, string Folder, uint Uid, string Thread, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments)
{
    public static MailSummary Of(MailAccount account, MailHeader h) => new(account.Address, h.FolderId, h.Uid, h.ThreadId, h.From, h.Subject, h.Date, h.Snippet, h.Seen, h.Starred, h.HasAttachments);
}

/// <param name="Next">The highest UID of this answer (or the UID asked for when it is empty): pass it as <c>since</c> to get only newer mail. 0 when the answer mixes several accounts (a UID belongs to one account).</param>
public sealed record MailList(IReadOnlyList<MailSummary> Mails, uint Next);

/// <summary>A folder with the account it belongs to (the account's address).</summary>
public sealed record AccountFolder(string Account, string Id, string Name, string Role, int Unread);

public sealed record FolderList(IReadOnlyList<AccountFolder> Folders);

/// <param name="Account">The account's address or id; the folders of all accounts when left out.</param>
public sealed record ListFoldersInput(string? Account = null);

/// <summary>The folders of the person's accounts: the one named, or all of them.</summary>
[Tool(Main = true)]
public sealed class ListFolders(IServiceProvider services) : Service<ListFoldersInput, FolderList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true };

    protected override Error? Validate(ListFoldersInput input)
    {
        var v = new Validator();
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    protected override async ValueTask<Result<FolderList>> Run(Call<ListFoldersInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        var folders = new List<AccountFolder>();
        foreach (var account in accounts.Value)
        {
            var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, c.Ct);
            if (server is null) continue;
            await using (server) folders.AddRange((await server.FoldersAsync(c.Ct)).Select(f => new AccountFolder(account.Address, f.Id, f.Name, f.Role, f.Unread)));
        }
        return new FolderList(folders);
    }
}

/// <param name="Folder">The folder's id as list_folders gives it, for example INBOX.</param>
/// <param name="Since">Only mail with a UID above this one; 0 for the newest of the folder from the start.</param>
/// <param name="Max">How many at most, 1 to 50.</param>
/// <param name="Account">The account's address or id; all accounts when left out.</param>
public sealed record ListMailInput(string Folder = "INBOX", uint Since = 0, int Max = 20, string? Account = null)
{
    public const int Limit = 50;
}

[Tool(Main = true)]
public sealed class ListMail(IServiceProvider services) : Service<ListMailInput, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true };

    protected override Error? Validate(ListMailInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        v.Int("max", input.Max, 1, ListMailInput.Limit);
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    protected override async ValueTask<Result<MailList>> Run(Call<ListMailInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        // a UID belongs to one account: "since" over several accounts would mean nothing
        if (accounts.Value.Count > 1 && c.In.Since > 0) return MailAccess.AccountNeeded(accounts.Value);
        var found = new List<MailSummary>();
        uint next = c.In.Since;
        foreach (var account in accounts.Value)
        {
            var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, c.Ct);
            if (server is null) continue;
            await using (server)
            {
                var headers = await server.HeadersAsync(c.In.Folder.Trim(), c.In.Since, c.In.Max, c.Ct);
                found.AddRange(headers.Take(c.In.Max).Select(h => MailSummary.Of(account, h)));
                if (headers.Count > 0) next = headers.Max(h => h.Uid);
            }
        }
        if (accounts.Value.Count == 1) return new MailList(found, next);
        return new MailList([.. found.OrderByDescending(m => m.Date).Take(c.In.Max)], 0);
    }
}

/// <param name="Query">Gmail's own search language, for example <c>from:anna after:2026/12/01 has:attachment</c>.</param>
/// <param name="Max">How many at most, 1 to 50.</param>
/// <param name="Account">The account's address or id; all accounts when left out.</param>
public sealed record SearchMailInput(string Query, int Max = 20, string? Account = null);

[Tool(Main = true)]
public sealed class SearchMail(IServiceProvider services) : Service<SearchMailInput, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true };

    protected override Error? Validate(SearchMailInput input)
    {
        var v = new Validator();
        v.Text("query", input.Query, 500);
        v.Int("max", input.Max, 1, ListMailInput.Limit);
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    protected override async ValueTask<Result<MailList>> Run(Call<SearchMailInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        var found = new List<MailSummary>();
        foreach (var account in accounts.Value)         // each account's own Gmail search, merged by date below
        {
            var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, c.Ct);
            if (server is null) continue;
            await using (server) found.AddRange((await server.SearchAsync(c.In.Query.Trim(), c.In.Max, c.Ct)).Take(c.In.Max).Select(h => MailSummary.Of(account, h)));
        }
        return new MailList([.. found.OrderByDescending(m => m.Date).Take(c.In.Max)], 0);
    }
}

/// <param name="Folder">The folder's id, as list_mail and search_mail give it.</param>
/// <param name="Uid">The mail's UID in that folder.</param>
/// <param name="Account">The account's address or id, as list_mail and search_mail give it. Needed when the person has several accounts.</param>
public sealed record ReadMailInput(string Folder, uint Uid, string? Account = null);

public sealed record AttachmentInfo(string Name, string ContentType, long Size);

/// <summary>A whole mail for a model: headers, recipients, the text, and the attachments by name and size (never their bytes).</summary>
public sealed record MailContent(MailSummary Mail, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Text, bool TextCut, IReadOnlyList<AttachmentInfo> Attachments);

/// <summary>Reads one mail. It never marks the mail as read (DECISIONS 8): the body is asked for with <c>markSeen: false</c>.</summary>
[Tool(Main = true)]
public sealed class ReadMail(IServiceProvider services) : Service<ReadMailInput, MailContent>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true };

    protected override Error? Validate(ReadMailInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        if (input.Uid == 0) v.Fail("uid", Validator.Required);
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    protected override async ValueTask<Result<MailContent>> Run(Call<ReadMailInput> c)
    {
        var account = await MailAccess.OneAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!account.Ok) return account.Error!;
        var server = await MailAccess.OpenAsync(services, c.UserId, account.Value.Id, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var folder = c.In.Folder.Trim();
            if (await MailAccess.FindAsync(server, folder, c.In.Uid, c.Ct) is null) return Error.NotFound("mail.not_found", "No such mail.");
            var body = await server.BodyAsync(folder, c.In.Uid, markSeen: false, c.Ct);
            var (text, cut) = MailAccess.PlainText(body);
            return new MailContent(MailSummary.Of(account.Value, body.Header), body.To, body.Cc, text, cut, [.. body.Attachments.Select(a => new AttachmentInfo(a.Name, a.ContentType, a.Size))]);
        }
    }
}
