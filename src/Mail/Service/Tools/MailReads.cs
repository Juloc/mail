using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;

namespace Mail.Tools;

// Slice C: the AI's free reads (DECISIONS 2, 8). They only look: the mailbox is opened through the factory, a body is always read with markSeen: false,
// and no answer carries the bytes of an attachment, only its name, type and size.

/// <summary>One mail as a list shows it: no text beyond the short snippet. <paramref name="Id"/> is the mail's lasting id: the tools that change mail take it with the account and the folder. <paramref name="Uid"/> is its number in the folder for now (read_mail takes it).</summary>
public sealed record MailSummary(string Account, string Folder, uint Uid, string Id, string Thread, string From, string Subject, DateTimeOffset Date, string Snippet, bool Seen, bool Starred, bool HasAttachments)
{
    public static MailSummary Of(MailAccount account, MailHeader h) => new(account.Address, h.FolderId, h.Uid, h.GmailId, h.ThreadId, h.From, h.Subject, h.Date, h.Snippet, h.Seen, h.Starred, h.HasAttachments);
}

/// <param name="Next">The highest UID of this answer (or the UID asked for when it is empty): pass it as <c>since</c> to get only newer mail. 0 when the answer mixes several accounts (a UID belongs to one account).</param>
public sealed record MailList(IReadOnlyList<MailSummary> Mails, uint Next);

/// <summary>A folder with the account it belongs to (the account's address).</summary>
public sealed record AccountFolder(string Account, string Id, string Name, string Role, int Unread);

/// <summary>How far the person lets the AI tidy an account: auto, review or off. With off, propose_move is refused for this account.</summary>
public sealed record AccountLevel(string Account, string Cleanup);

public sealed record FolderList(IReadOnlyList<AccountFolder> Folders, IReadOnlyList<AccountLevel> Accounts);

/// <param name="Account">The account's address or id; the folders of all accounts when left out.</param>
public sealed record ListFoldersInput(string? Account = null);

/// <summary>The folders of the person's accounts: the one named, or all of them.</summary>
[Tool(Main = true)]
public sealed class ListFolders(IServiceProvider services) : Service<ListFoldersInput, FolderList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    protected override Error? Validate(ListFoldersInput input)
    {
        var v = new Validator();
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    // Mail's own copy: the folders the sync keeps per account (the sync worker updates it every minute). $1 owner.
    private const string CachedSql = "select account_id, folder_id, name, role, unread from mail_sync where owner_id = $1 order by account_id, lower(name), folder_id";

    protected override async ValueTask<Result<FolderList>> Run(Call<ListFoldersInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        var batch = c.Sql.Batch();
        var cached = batch.Add(CachedSql, static r => (Account: r.GetGuid(0), Folder: new MailFolder(r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4))), c.UserId);
        await batch.RunAsync(c.Ct);
        var folders = new List<AccountFolder>();
        var levels = accounts.Value.Select(a => new AccountLevel(a.Address, a.Cleanup)).ToList();
        var live = new List<MailAccount>();               // an account whose first sync is not done yet is asked live
        foreach (var account in accounts.Value)
        {
            var mine = cached.Items.Where(x => x.Account == account.Id).ToList();
            if (mine.Count == 0) live.Add(account);
            else folders.AddRange(mine.Select(x => new AccountFolder(account.Address, x.Folder.Id, x.Folder.Name, x.Folder.Role, x.Folder.Unread)));
        }
        if (live.Count == 0) return new FolderList(folders, levels);
        var asked = await MailAccess.LiveAsync<List<AccountFolder>>(async ct =>
        {
            var found = new List<AccountFolder>();
            foreach (var account in live)
            {
                var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, ct);
                if (server is null) continue;
                await using (server) found.AddRange((await server.FoldersAsync(ct)).Where(f => f.Role != "all").Select(f => new AccountFolder(account.Address, f.Id, f.Name, f.Role, f.Unread)));          // All Mail is no list of its own
            }
            return found;
        }, c.Ct);
        if (!asked.Ok) return asked.Error!;
        folders.AddRange(asked.Value);
        return new FolderList(folders, levels);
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
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    protected override Error? Validate(ListMailInput input)
    {
        var v = new Validator();
        v.Text("folder", input.Folder, 200);
        v.Int("max", input.Max, 1, ListMailInput.Limit);
        v.OptionalText("account", input.Account, 200);
        return v.Error;
    }

    // Mail's own copy of the headers (never the text). $1 owner, $2 account, $3 folder, $4 since, $5 max. The first answer says whether the folder is in the copy at all.
    private const string KnownSql = "select count(*)::int from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3";

    private const string NewestSql = """
        select folder_id, uid, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, gmail_id, arrived
        from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3
        order by coalesce(arrived, date) desc, uid desc limit $4
        """;

    private const string AfterSql = """
        select folder_id, uid, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, gmail_id, arrived
        from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid > $4
        order by uid limit $5
        """;

    private static MailHeader Header(System.Data.Common.DbDataReader r) =>
        new(r.GetString(0), (uint)r.GetInt64(1), r.GetString(10), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5), r.GetString(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9), 0, r.IsDBNull(11) ? null : r.GetFieldValue<DateTimeOffset>(11));

    /// <summary>The headers of the folder from Mail's copy, or null when the folder is not in it (All Mail, a label the sync does not keep).</summary>
    private async ValueTask<IReadOnlyList<MailHeader>?> CachedAsync(Call<ListMailInput> c, Guid account, string folder)
    {
        var batch = c.Sql.Batch();
        var known = batch.Add(KnownSql, static r => r.GetInt32(0), c.UserId, account, folder);
        var rows = c.In.Since == 0
            ? batch.Add(NewestSql, Header, c.UserId, account, folder, c.In.Max)
            : batch.Add(AfterSql, Header, c.UserId, account, folder, (long)c.In.Since, c.In.Max);
        await batch.RunAsync(c.Ct);
        return known.Items[0] > 0 ? rows.Items : null;
    }

    protected override async ValueTask<Result<MailList>> Run(Call<ListMailInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        // a UID belongs to one account: "since" over several accounts would mean nothing
        if (accounts.Value.Count > 1 && c.In.Since > 0) return MailAccess.AccountNeeded(accounts.Value);
        var folder = c.In.Folder.Trim();
        var found = new List<(DateTimeOffset At, MailSummary Mail)>();
        uint next = c.In.Since;
        var live = new List<MailAccount>();
        foreach (var account in accounts.Value)
        {
            if (await CachedAsync(c, account.Id, folder) is not { } headers) { live.Add(account); continue; }
            found.AddRange(headers.Select(h => (h.Arrived ?? h.Date, MailSummary.Of(account, h))));
            if (headers.Count > 0) next = headers.Max(h => h.Uid);
        }
        if (live.Count > 0)
        {
            var asked = await MailAccess.LiveAsync<List<(MailAccount Account, IReadOnlyList<MailHeader> Headers)>>(async ct =>
            {
                var got = new List<(MailAccount, IReadOnlyList<MailHeader>)>();
                foreach (var account in live)
                {
                    var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, ct);
                    if (server is null) continue;
                    await using (server) got.Add((account, await server.HeadersAsync(folder, c.In.Since, c.In.Max, ct)));
                }
                return got;
            }, c.Ct);
            if (!asked.Ok) return asked.Error!;
            foreach (var (account, headers) in asked.Value)
            {
                found.AddRange(headers.Take(c.In.Max).Select(h => (h.Arrived ?? h.Date, MailSummary.Of(account, h))));
                if (headers.Count > 0) next = headers.Max(h => h.Uid);
            }
        }
        if (accounts.Value.Count == 1) return new MailList([.. found.Select(f => f.Mail)], next);
        return new MailList([.. found.OrderByDescending(f => f.At).Select(f => f.Mail).Take(c.In.Max)], 0);
    }
}

/// <param name="Query">Gmail's own search language, for example <c>from:anna after:2026/12/01 has:attachment</c>.</param>
/// <param name="Max">How many at most, 1 to 50.</param>
/// <param name="Account">The account's address or id; all accounts when left out.</param>
public sealed record SearchMailInput(string Query, int Max = 20, string? Account = null);

[Tool(Main = true)]
public sealed class SearchMail(IServiceProvider services) : Service<SearchMailInput, MailList>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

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
        return await MailAccess.LiveAsync<MailList>(async ct =>
        {
            var found = new List<(DateTimeOffset At, MailSummary Mail)>();
            foreach (var account in accounts.Value)         // each account's own Gmail search, merged by date below
            {
                var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, ct);
                if (server is null) continue;
                await using (server) found.AddRange((await server.SearchAsync(c.In.Query.Trim(), c.In.Max, ct)).Take(c.In.Max).Select(h => (h.Arrived ?? h.Date, MailSummary.Of(account, h))));
            }
            return new MailList([.. found.OrderByDescending(f => f.At).Select(f => f.Mail).Take(c.In.Max)], 0);
        }, c.Ct);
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
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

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
        return await MailAccess.LiveAsync(ct => Read(c, account.Value, ct), c.Ct);
    }

    private async ValueTask<Result<MailContent>> Read(Call<ReadMailInput> c, MailAccount account, CancellationToken ct)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, account.Id, ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var folder = c.In.Folder.Trim();
            if (await MailAccess.FindAsync(server, folder, c.In.Uid, ct) is null) return Error.NotFound("mail.not_found", "No such mail.");
            var body = await server.BodyAsync(folder, c.In.Uid, markSeen: false, ct);
            var (text, cut) = MailAccess.PlainText(body);
            return new MailContent(MailSummary.Of(account, body.Header), body.To, body.Cc, text, cut, [.. body.Attachments.Select(a => new AttachmentInfo(a.Name, a.ContentType, a.Size))]);
        }
    }
}
