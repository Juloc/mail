using Base.Data;
using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Mailboxes;

/// <summary>What the form of a mailbox sends. The password is in it: it is never written by <see cref="ToString"/>, never logged and never part of an answer.</summary>
public sealed record MailboxInput(Guid? Id, string Name, string Address, string Password, string Cleanup = Mail.Data.Mailbox.Cleanup.Off, string CouponFolder = "", bool CouponPromos = false)
{
    /// <summary>Instead of a folder: make one and take it (the archive of a mailbox that has none).</summary>
    public const string NewFolder = "+new";

    /// <summary><see cref="AccountKind"/>. For a Gmail mailbox the servers below are not read.</summary>
    public string Kind { get; init; } = AccountKind.Gmail;
    public string ImapHost { get; init; } = "";
    /// <summary>993 (encrypted from the first byte) or 143 (STARTTLS).</summary>
    public int ImapPort { get; init; } = 993;
    public string SmtpHost { get; init; } = "";
    /// <summary>465 (encrypted from the first byte) or 587 (STARTTLS).</summary>
    public int SmtpPort { get; init; } = 465;
    public string UserName { get; init; } = "";
    public FolderChoice Folders { get; init; } = new();

    public override string ToString() => "MailboxInput";

    /// <summary>
    /// The input as it is used: texts trimmed. A Gmail app password goes without the spaces Google shows it with ("abcd efgh ijkl mnop"); any other password is taken exactly as typed, spaces and all.
    /// </summary>
    internal MailboxInput Clean() => this with
    {
        CouponFolder = (CouponFolder ?? "").Trim(), Name = (Name ?? "").Trim(), Address = (Address ?? "").Trim(),
        Password = Kind == AccountKind.Other ? Password ?? "" : new string((Password ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()),
        ImapHost = Host(ImapHost), SmtpHost = Host(SmtpHost), UserName = (UserName ?? "").Trim(), CouponPromos = CouponPromos && Kind != AccountKind.Other,
    };

    private static string Host(string? host) => (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>The details these make; a Gmail mailbox has Google's servers, whatever was sent.</summary>
    internal AccountDetails Details() => Kind == AccountKind.Other
        ? new AccountDetails(Name, Address, ImapHost, ImapPort, SmtpHost, SmtpPort, Cleanup, CouponFolder)
        {
            Kind = AccountKind.Other, UserName = UserName, Folders = Folders,
            ImapSecurity = ImapPort == 143 ? MailSecurity.StartTls : MailSecurity.Tls, SmtpSecurity = SmtpPort == 587 ? MailSecurity.StartTls : MailSecurity.Tls,
        }
        : Gmail.Details(Name, Address, Cleanup, CouponFolder, CouponPromos);

    internal static Validator Check(MailboxInput raw, bool passwordNeeded)
    {
        var v = new Validator();
        var i = raw.Clean();
        v.Text("name", i.Name, 40);
        v.OneOf("kind", i.Kind, [AccountKind.Gmail, AccountKind.Other]);
        v.OneOf("cleanup", i.Cleanup, Mail.Data.Mailbox.Cleanup.All);
        if ((i.CouponFolder ?? "").Length > 200) v.Fail("coupon_folder", Validator.TooLong);
        var address = v.Text("address", i.Address, 254);
        if (address.Length > 0 && (address.Count(ch => ch == '@') != 1 || address.StartsWith('@') || address.EndsWith('@') || address.Any(char.IsWhiteSpace) || !address[(address.IndexOf('@') + 1)..].Contains('.')))
            v.Fail("address", Validator.NotValid);
        if (i.Password.Length == 0) { if (passwordNeeded) v.Fail("password", Validator.Required); }
        else if (i.Password.Length > (i.Kind == AccountKind.Other ? 200 : 100)) v.Fail("password", Validator.TooLong);
        if (i.Kind != AccountKind.Other) return v;
        Server("imap_host", i.ImapHost, i.ImapPort);
        Server("smtp_host", i.SmtpHost, i.SmtpPort);
        if (i.ImapPort is not (993 or 143)) v.Fail("imap_port", Validator.NotValid);
        if (i.SmtpPort is not (465 or 587)) v.Fail("smtp_port", Validator.NotValid);
        if (i.UserName.Length > 254 || i.UserName.Any(char.IsControl)) v.Fail("user_name", Validator.NotValid);
        foreach (var (field, folder) in new[] { ("drafts_folder", i.Folders.Drafts), ("sent_folder", i.Folders.Sent), ("trash_folder", i.Folders.Trash), ("archive_folder", i.Folders.Archive) })
            if (folder.Length > 200) v.Fail(field, Validator.TooLong);
        return v;

        // the name through the outside-address check as typed; what it leads to is judged when the connection is made
        void Server(string field, string host, int port)
        {
            if (host.Length == 0) v.Fail(field, Validator.Required);
            else if (!Base.Web.Net.Outbound.CheckHost(host, port, new Base.Web.Net.OutboundRules()).Ok) v.Fail(field, "mailbox.host");
        }
    }
}

/// <summary>The unread count of a mailbox that "Prüfen" found.</summary>
public sealed record MailboxCheck(int Unread);

/// <summary>The person's connected mailboxes for the settings (only their own: DATA-03). Never a password, not even sealed.</summary>
[NoTool("the settings list of the person's own mailboxes; the AI reads its accounts through the tools")]
public sealed class ListMailboxes : Service<None, IReadOnlyList<MailAccount>>
{
    public override ServiceInfo Info => new(Op.Read, Permissions.Session);

    protected override async ValueTask<Result<IReadOnlyList<MailAccount>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync($"select {AccountStore.ListColumns} from mail_account where owner_id = $1 order by lower(name), lower(address), id", AccountStore.ReadListed, c.Ct, c.UserId);
}

/// <summary>One mailbox of the person for the dialog; another person's is "not found" (DATA-03).</summary>
[NoTool("the settings dialog of the person's own mailbox")]
public sealed class ReadMailbox : Service<Guid, MailAccount>
{
    public override ServiceInfo Info => new(Op.Read, Permissions.Session);

    protected override async ValueTask<Result<MailAccount>> Run(Call<Guid> c)
    {
        // with the mails of the outbox that would go with the mailbox (the question before "Entfernen" names them)
        var rows = await c.Sql.QueryAsync($"select {AccountStore.Columns}, (select count(*)::int from mail_outbox o where o.owner_id = mail_account.owner_id and o.account_id = mail_account.id), (select count(*)::int from mail_text t where t.owner_id = mail_account.owner_id and t.account_id = mail_account.id and t.sealed is not null), (select count(distinct h.gmail_id)::int from mail_header h where h.owner_id = mail_account.owner_id and h.account_id = mail_account.id and h.gmail_id <> '') from mail_account where owner_id = $1 and id = $2",
            static r => AccountStore.Read(r) with { Unsent = r.GetInt32(AccountStore.After), TextsKept = r.GetInt32(AccountStore.After + 1), Mails = r.GetInt32(AccountStore.After + 2) }, c.Ct, c.UserId, c.In);
        if (rows.Count != 1) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        // the labels the coupon source may be (S3): the account's label folders of the cache, only this person's (DATA-01)
        var folders = await c.Sql.QueryAsync("select folder_id, name, role from mail_sync where owner_id = $1 and account_id = $2 order by lower(name), folder_id", static r => new CachedFolder(r.GetString(0), r.GetString(1), r.GetString(2)), c.Ct, c.UserId, c.In);
        return rows[0] with { Labels = [.. folders.Where(f => f.Role == "label").Select(f => new MailLabel(f.Id, f.Name))], Cached = folders };
    }
}

/// <summary>
/// Connects a mailbox or changes one: the name, the address and the password the person types, and for a mailbox at another server than Gmail the two servers (Gmail's are fixed, <see cref="Gmail"/>). The mailbox is opened first
/// and saved only when that works, so a typo is caught; the password is sealed at once (<see cref="AccountStore"/>) and an empty password on an edit keeps the old one, only while the servers and the sign-in name stay
/// (<see cref="MailAccount.SameSignIn"/>). Saving hands out what reaches beyond the app: a password for the person's whole mail, so it declares the step-up (AUTH-15) and the button of the form is the confirmation
/// (<c>Form.Confirms</c>, decision 465). Never a tool (TOOL-04): the AI must not be able to connect a mailbox.
/// </summary>
[NoTool("it takes a mailbox password: a secret that reaches beyond the app (TOOL-04)")]
public sealed class SaveMailbox(AccountStore store, MailboxChecker checker, TimeProvider clock, Mail.Reading.HtmlStore opened, Mail.Inbox.SearchStore searches, IMailServerFactory servers) : Service<MailboxInput, MailAccount>
{
    public const string Purpose = "mailbox.save";

    public override ServiceInfo Info => new(Op.Execute, Permissions.Session) { StepUp = Purpose, Secret = true };

    protected override Error? Validate(MailboxInput input) => MailboxInput.Check(input, passwordNeeded: input.Id is null).Error;

    protected override async ValueTask<Result<MailAccount>> Run(Call<MailboxInput> c)
    {
        var i = c.In.Clean();
        var stored = i.Id is { } sid ? await store.GetAsync(c.UserId, sid, c.Ct) : null;
        if (i.Id is not null && (stored is null || stored.Kind != i.Kind)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        // the coupon source must be one of the account's own labels (or none); a new mailbox has no labels yet
        if (i.CouponFolder.Length > 0 && (i.Id is not { } own || !await store.HasLabelAsync(c.UserId, own, i.CouponFolder, c.Ct))) return Wrong("coupon_folder");
        // a chosen folder must be one of the account's own, as Mail's copy knows them; "make one" only for the archive of a saved mailbox
        var making = i.Kind == AccountKind.Other && i.Id is not null && i.Folders.Archive == MailboxInput.NewFolder;
        if (i.Kind == AccountKind.Other)
            foreach (var (field, folder) in new[] { ("drafts_folder", i.Folders.Drafts), ("sent_folder", i.Folders.Sent), ("trash_folder", i.Folders.Trash), ("archive_folder", making ? "" : i.Folders.Archive) })
                if (folder.Length > 0 && (i.Id is not { } known || !await store.HasFolderAsync(c.UserId, known, folder, c.Ct))) return Wrong(field);
        var details = (making ? i with { Folders = i.Folders with { Archive = "" } } : i).Details();
        // the servers are asked only when what the check looks at changed: a new mailbox, another address, server or sign-in name, or a new password. A change of the name or of the AI's settings saves at once
        // (asking lists folders and took over a minute for a large mailbox, so a save looked hung) and keeps the time of the last check.
        var unchanged = stored is not null && i.Password.Length == 0 && string.Equals(stored.Address, i.Address, StringComparison.OrdinalIgnoreCase) && stored.SameSignIn(details.AsAccount());
        if (!unchanged)
        {
            var checkedMailbox = await checker.CheckAsync(c.UserId, i.Id, details.AsAccount(i.Id ?? default, c.UserId), i.Password, c.Ct);
            if (!checkedMailbox.Ok) return checkedMailbox.Error!;
        }
        var now = clock.GetUtcNow();
        try
        {
            MailAccount saved;
            if (stored is not null)
            {
                if (!await store.UpdateAsync(c.UserId, stored.Id, details, i.Password.Length == 0 ? null : i.Password, unchanged ? stored.CheckedAt : now, c.Ct)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
                saved = (await store.GetAsync(c.UserId, stored.Id, c.Ct))!;
                // another sign-in at another server is another mailbox: nothing of the old one stays
                if (saved.Kind == AccountKind.Other && (saved.Login != stored.Login || !string.Equals(saved.ImapHost, stored.ImapHost, StringComparison.OrdinalIgnoreCase))) await store.ForgetCopyAsync(c.UserId, stored.Id, c.Ct);
                else await store.SetRolesAsync(c.UserId, stored.Id, saved.Folders, c.Ct);          // the lists and actions know the chosen folders at once
                if (!unchanged) { opened.Forget(c.UserId, stored.Id); searches.Forget(c.UserId); }          // another address is another mailbox: nothing of the old one stays in memory
            }
            else saved = await store.AddAsync(c.UserId, details, i.Password, now, c.Ct);
            if (making && await MakeArchiveAsync(c.UserId, saved, c.Ct) is { } failed) return failed;
            MailboxMenus.Set(c.UserId, await store.ListAsync(c.UserId, c.Ct));          // the menu shows "Aufräumen" and "Gutscheine" at once
            return saved;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new Error(ErrorKind.Invalid, "invalid", "This address is already connected.", new Dictionary<string, string> { ["address"] = "mailbox.duplicate" });
        }
    }

    private static Error Wrong(string field)
    {
        var bad = new Validator();
        bad.Fail(field, Validator.NotValid);
        return bad.Error!;
    }

    // the folder "Archive" on the server, taken as the archive; the rest is saved already, so a server that refuses leaves only the choice to be made again
    private async Task<Error?> MakeArchiveAsync(Guid owner, MailAccount account, CancellationToken ct)
    {
        try
        {
            await using var server = await servers.OpenAsync(owner, account.Id, ct);
            if (server is null) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
            var made = await server.CreateFolderAsync("Archive", ct);
            var folders = account.Folders with { Archive = made.Id };
            await store.UpdateAsync(owner, account.Id, AccountDetails.Of(account) with { Folders = folders }, null, account.CheckedAt, ct);
            await store.AddFolderAsync(owner, account.Id, made.Id, made.Name, "archive", ct);
            return null;
        }
        catch (MailServerException) { return Error.Invalid("mailbox.folder_failed", "The mail server did not create the folder."); }
    }
}

/// <summary>
/// "Prüfen": opens the mailbox read-only and counts the unread mails of the inbox (for another server than Gmail also signs in at the outgoing one); for a saved mailbox it sets the time it was last checked. A typed password
/// is tried as typed, an empty one uses the stored one, towards the servers it was typed for. Nothing is saved otherwise; no step-up is needed because no stored password goes to a server it was not typed for.
/// </summary>
[NoTool("it opens a mailbox with a password the person types; the AI's check is check_mailbox, which takes none")]
public sealed class CheckMailboxForm(AccountStore store, MailboxChecker checker, TimeProvider clock) : Service<MailboxInput, MailboxCheck>
{
    public override ServiceInfo Info => new(Op.Execute, Permissions.Session) { Secret = true };

    protected override Error? Validate(MailboxInput input) => MailboxInput.Check(input, passwordNeeded: false).Error;

    protected override async ValueTask<Result<MailboxCheck>> Run(Call<MailboxInput> c)
    {
        var i = c.In.Clean();
        var stored = i.Id is { } id ? await store.GetAsync(c.UserId, id, c.Ct) : null;
        if (i.Id is not null && (stored is null || stored.Kind != i.Kind)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        var settings = (i with { Folders = new() }).Details().AsAccount(i.Id ?? default, c.UserId);
        var result = await checker.CheckAsync(c.UserId, i.Id, settings, i.Password, c.Ct);
        if (!result.Ok) return result.Error!;
        // a saved mailbox that was checked as it is saved carries the time; a typed password that works is not saved by "Prüfen"
        if (stored is not null && string.Equals(stored.Address, i.Address, StringComparison.OrdinalIgnoreCase) && stored.SameSignIn(settings) && i.Password.Length == 0)
            await store.CheckedAsync(c.UserId, stored.Id, clock.GetUtcNow(), c.Ct);
        return new MailboxCheck(result.Value);
    }
}

/// <summary>"Server suchen": the servers the address's own domain names (<see cref="IServerFinder"/>), only to fill the fields; nothing is opened and no password is taken.</summary>
[NoTool("it only fills the fields of the settings dialog")]
public sealed class FindServers(IServerFinder finder) : Service<string, FoundServers>
{
    public override ServiceInfo Info => new(Op.Execute, Permissions.Session);

    protected override async ValueTask<Result<FoundServers>> Run(Call<string> c)
    {
        var address = (c.In ?? "").Trim();
        if (address.Length is 0 or > 254 || address.Count(ch => ch == '@') != 1 || address.EndsWith('@')) return Wrong();
        var found = await finder.FindAsync(address, c.Ct);
        return found.Any ? found : Error.Invalid("mailbox.servers_not_found", "No servers were found for this address. Type them in.");

        static Error Wrong()
        {
            var bad = new Validator();
            bad.Fail("address", Validator.NotValid);
            return bad.Error!;
        }
    }
}

/// <summary>The switch "Texte auf dem Server behalten" of one mailbox.</summary>
public sealed record KeepTextsInput(Guid Id, bool Keep);

/// <summary>Turns keeping the texts of one mailbox on or off (DECISIONS 71); off deletes what is kept of it, also from memory.</summary>
[NoTool("what lies on the server is the person's own choice, in the settings of the mailbox")]
public sealed class SetKeepTexts(NpgsqlDataSource db, Mail.Reading.MailTexts texts, IServiceProvider services, Mail.Reading.HtmlStore opened) : Service<KeepTextsInput, None>
{
    public override ServiceInfo Info => new(Op.Write, Permissions.Session);

    protected override async ValueTask<Result<None>> Run(Call<KeepTextsInput> c)
    {
        var (id, keep) = c.In;
        // the switch first: from then on nothing more is written, then what lies there goes
        if (await db.ExecAsync("update mail_account set keep_texts = $3 where owner_id = $1 and id = $2", c.Ct, c.UserId, id, keep) == 0) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        if (keep) texts.Wake();
        else
        {
            await texts.ForgetAsync(c.UserId, id, c.Ct);
            (services.GetService(typeof(Mail.Reading.MailMemory)) as Mail.Reading.MailMemory)?.Forget(id);
            opened.Forget(c.UserId, id);
        }
        return new None();
    }
}
