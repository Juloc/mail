using Base.Accounts;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Mail.Data.Mailbox;

/// <summary>How far the AI may tidy a mailbox: <see cref="Auto"/> moves into the person's labels without asking, <see cref="Review"/> proposes and the person confirms, <see cref="Off"/> never moves (the default).</summary>
public static class Cleanup
{
    public const string Auto = "auto", Review = "review", Off = "off";
    public static readonly IReadOnlyList<string> All = [Auto, Review, Off];
}

/// <summary>What a mailbox is: at Gmail, with its fixed servers, or at another mail server with the servers the person gave.</summary>
public static class AccountKind
{
    public const string Gmail = "gmail", Other = "other";
}

/// <summary>How a connection is encrypted: from the first byte, or by STARTTLS, which the server must then offer. There is no way without.</summary>
public static class MailSecurity
{
    public const string Tls = "tls", StartTls = "starttls";
}

/// <summary>The folders a person chose by hand for their part (ids as the server knows them; empty: the server's marks and the usual names decide).</summary>
public sealed record FolderChoice(string Drafts = "", string Sent = "", string Trash = "", string Archive = "");

/// <summary>One connected mailbox of a person. <see cref="SyncedAt"/> is the newest sync of any of its folders (only the list reads it; else null), <see cref="CheckedAt"/> only the last manual check. <see cref="Name"/> is the shown name ("Privat"). Never holds the app password: it stays sealed in the row and is opened only by <see cref="MailServerFactory"/>.</summary>
public sealed record MailAccount(Guid Id, Guid OwnerId, string Name, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, DateTimeOffset? CheckedAt, DateTimeOffset? SyncedAt = null, string Cleanup = Cleanup.Off,
    string CouponFolder = "", bool CouponPromos = false, IReadOnlyList<MailLabel>? Labels = null, int Unsent = 0)
{
    /// <summary>What a chip or a list shows: the name, else the address.</summary>
    public string Label => Name.Length > 0 ? Name : Address;

    /// <summary>The texts of its mails are kept on the server, sealed (DECISIONS 71).</summary>
    public bool KeepTexts { get; init; } = true;

    /// <summary>Of <see cref="Mails"/> the texts of this many are kept; both only read for the settings.</summary>
    public int TextsKept { get; init; }

    public int Mails { get; init; }

    /// <summary><see cref="AccountKind"/>.</summary>
    public string Kind { get; init; } = AccountKind.Gmail;
    /// <summary><see cref="MailSecurity"/> of the incoming server.</summary>
    public string ImapSecurity { get; init; } = MailSecurity.Tls;
    /// <summary><see cref="MailSecurity"/> of the outgoing server.</summary>
    public string SmtpSecurity { get; init; } = MailSecurity.Tls;
    /// <summary>The name for the sign-in; empty: the address.</summary>
    public string UserName { get; init; } = "";
    public FolderChoice Folders { get; init; } = new();
    /// <summary>The folders Mail's copy knows, for the settings dialog only.</summary>
    public IReadOnlyList<CachedFolder>? Cached { get; init; }

    /// <summary>What the person signs in with.</summary>
    public string Login => UserName.Length > 0 ? UserName : Address;

    /// <summary>
    /// Whether a password stored for this account may go to where <paramref name="other"/> points. A Gmail account always goes to Google. Another one only to the very servers and sign-in name it was typed for:
    /// whoever changes a server must type the password again, so a stored password never goes to a server somebody else named.
    /// </summary>
    public bool SameSignIn(MailAccount other) => Kind == other.Kind && (Kind == AccountKind.Gmail
        || (Same(ImapHost, other.ImapHost) && ImapPort == other.ImapPort && ImapSecurity == other.ImapSecurity
            && Same(SmtpHost, other.SmtpHost) && SmtpPort == other.SmtpPort && SmtpSecurity == other.SmtpSecurity && Login == other.Login));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A label folder of an account (id as the server knows it, the name the person gave it): what the coupon source may be (S3).</summary>
public sealed record MailLabel(string Id, string Name);

/// <summary>A folder of an account as Mail's copy knows it, with its part (<see cref="MailFolder.Role"/>).</summary>
public sealed record CachedFolder(string Id, string Name, string Role);

/// <summary>What a person gives for an account (the password comes apart: it is sealed at once).</summary>
public sealed record AccountDetails(string Name, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, string Cleanup = Mail.Data.Mailbox.Cleanup.Off, string CouponFolder = "", bool CouponPromos = false)
{
    public string Kind { get; init; } = AccountKind.Gmail;
    public string ImapSecurity { get; init; } = MailSecurity.Tls;
    public string SmtpSecurity { get; init; } = MailSecurity.Tls;
    public string UserName { get; init; } = "";
    public FolderChoice Folders { get; init; } = new();

    /// <summary>The details an account has.</summary>
    public static AccountDetails Of(MailAccount a) => new(a.Name, a.Address, a.ImapHost, a.ImapPort, a.SmtpHost, a.SmtpPort, a.Cleanup, a.CouponFolder, a.CouponPromos)
    {
        Kind = a.Kind, ImapSecurity = a.ImapSecurity, SmtpSecurity = a.SmtpSecurity, UserName = a.UserName, Folders = a.Folders,
    };

    /// <summary>The account these details would be, for a check before it is saved.</summary>
    public MailAccount AsAccount(Guid id = default, Guid ownerId = default) => new(id, ownerId, Name, Address, ImapHost, ImapPort, SmtpHost, SmtpPort, null, Cleanup: Cleanup, CouponFolder: CouponFolder, CouponPromos: CouponPromos)
    {
        Kind = Kind, ImapSecurity = ImapSecurity, SmtpSecurity = SmtpSecurity, UserName = UserName, Folders = Folders,
    };
}

/// <summary>A row with the sealed app password (nonce, tag and cipher text of <see cref="SecretBox"/>); for the factory only.</summary>
public sealed record SealedAccount(MailAccount Account, byte[] Secret);

/// <summary>
/// The accounts of a person (table <c>mail_account</c>, several per person). The app password is sealed with <see cref="SecretBox.Encrypt"/> bound to the ACCOUNT's id, so a sealed value of one account never opens
/// for another; no method returns the plain password, so it can leave only through the factory that connects with it. Every statement names the owner (DATA-03): an account of another person is "not found".
/// </summary>
public sealed class AccountStore(NpgsqlDataSource db, SecretBox box)
{
    /// <summary>An account was added, changed or removed (its id): the inbox watcher looks again at once instead of at its next look.</summary>
    public event Action<Guid>? Changed;

    /// <summary>The columns of a <see cref="MailAccount"/> and how to read them, for a service that reads through its own call's connection (the page budgets count a store's own connection).</summary>
    internal const string Columns = "id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, checked_at, cleanup, coupon_folder, coupon_promos, kind, imap_security, smtp_security, user_name, drafts_folder, sent_folder, trash_folder, archive_folder, keep_texts";

    /// <summary>Where the column after <see cref="Columns"/> stands.</summary>
    internal const int After = 21;

    internal static MailAccount Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetString(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), Cleanup: r.GetString(9), CouponFolder: r.GetString(10), CouponPromos: r.GetBoolean(11))
        {
            KeepTexts = r.GetBoolean(20), Kind = r.GetString(12), ImapSecurity = r.GetString(13), SmtpSecurity = r.GetString(14), UserName = r.GetString(15),
            Folders = new(r.GetString(16), r.GetString(17), r.GetString(18), r.GetString(19)),
        };

    /// <summary>The columns of a list: <see cref="Columns"/> and the newest <c>mail_sync.synced_at</c> of the account (same owner, DATA-01), in one query.</summary>
    internal const string ListColumns = Columns + ", (select max(s.synced_at) from mail_sync s where s.owner_id = mail_account.owner_id and s.account_id = mail_account.id)";

    internal static MailAccount ReadListed(NpgsqlDataReader r) => Read(r) with { SyncedAt = r.IsDBNull(After) ? null : r.GetFieldValue<DateTimeOffset>(After) };

    /// <summary>The person's accounts by name (then address), with the time of their last sync.</summary>
    public async Task<IReadOnlyList<MailAccount>> ListAsync(Guid ownerId, CancellationToken ct) =>
        await db.QueryAsync($"select {ListColumns} from mail_account where owner_id = $1 order by lower(name), lower(address), id", ReadListed, ct, ownerId);

    public async Task<MailAccount?> GetAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns} from mail_account where owner_id = $1 and id = $2", Read, ct, ownerId, accountId)).FirstOrDefault();

    /// <summary>Whether the folder is one of this account's labels in the sync cache (S3: the only folders a coupon source may be). Only the person's own account (DATA-03).</summary>
    public async Task<bool> HasLabelAsync(Guid ownerId, Guid accountId, string folderId, CancellationToken ct) =>
        (await db.QueryAsync("select 1 from mail_sync where owner_id = $1 and account_id = $2 and role = 'label' and folder_id = $3", static r => r.GetInt32(0), ct, ownerId, accountId, folderId)).Count > 0;

    /// <summary>Whether Mail's copy knows this folder of the account, other than the inbox: what a person may choose for a part.</summary>
    public async Task<bool> HasFolderAsync(Guid ownerId, Guid accountId, string folderId, CancellationToken ct) =>
        (await db.QueryAsync("select 1 from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3 and role <> 'inbox'", static r => r.GetInt32(0), ct, ownerId, accountId, folderId)).Count > 0;

    /// <summary>Writes the chosen folders into Mail's copy: each has its part and no other folder has it. What was set back to "by itself" the next sync tells.</summary>
    public async Task SetRolesAsync(Guid ownerId, Guid accountId, FolderChoice chosen, CancellationToken ct)
    {
        foreach (var (folder, role) in new[] { (chosen.Drafts, "drafts"), (chosen.Sent, "sent"), (chosen.Trash, "trash"), (chosen.Archive, "archive") })
            if (folder.Length > 0)
                await db.ExecAsync("update mail_sync set role = case when folder_id = $3 then $4 else 'label' end where owner_id = $1 and account_id = $2 and (folder_id = $3 or role = $4) and role <> 'inbox'", ct, ownerId, accountId, folder, role);
    }

    /// <summary>A folder Mail just made, so it is known before the next sync.</summary>
    public async Task AddFolderAsync(Guid ownerId, Guid accountId, string folderId, string name, string role, CancellationToken ct) =>
        await db.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread) values ($1, $2, $3, $4, $5, 0) on conflict (account_id, folder_id) do update set role = excluded.role", ct, ownerId, accountId, folderId, name, role);

    /// <summary>The Gmail id Mail's copy knows under this number, or null when it knows no mail there. Only the person's own account (DATA-03).</summary>
    public async Task<string?> CachedGmailIdAsync(Guid ownerId, Guid accountId, string folderId, uint uid, CancellationToken ct) =>
        (await db.QueryAsync("select gmail_id from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = $4", static r => r.GetString(0), ct, ownerId, accountId, folderId, (long)uid)).FirstOrDefault();

    /// <summary>The row with its sealed password, for the factory: nothing for a person whose access does not hold.</summary>
    public async Task<SealedAccount?> GetSealedAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns}, secret from mail_account where owner_id = $1 and id = $2 and {Access.Holds("mail_account.owner_id")}", r => new SealedAccount(Read(r), r.GetFieldValue<byte[]>(After)), ct, ownerId, accountId)).FirstOrDefault();

    /// <summary>Connects a new account; the password is sealed here (bound to the new account's id) and not kept. The same address twice for one person is refused by the database (unique violation).</summary>
    public async Task<MailAccount> AddAsync(Guid ownerId, AccountDetails d, string password, DateTimeOffset? checkedAt, CancellationToken ct)
    {
        var id = Ids.New();
        await db.ExecAsync("""
            insert into mail_account (id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, secret, checked_at, cleanup, coupon_folder, coupon_promos,
              kind, imap_security, smtp_security, user_name, drafts_folder, sent_folder, trash_folder, archive_folder)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21)
            """, ct, id, ownerId, d.Name, d.Address, d.ImapHost, d.ImapPort, d.SmtpHost, d.SmtpPort, box.Encrypt(password, id), checkedAt, d.Cleanup, d.CouponFolder, d.CouponPromos,
            d.Kind, d.ImapSecurity, d.SmtpSecurity, d.UserName, d.Folders.Drafts, d.Folders.Sent, d.Folders.Trash, d.Folders.Archive);
        Changed?.Invoke(id);
        return d.AsAccount(id, ownerId) with { CheckedAt = checkedAt };
    }

    /// <summary>Changes the details of an account (never its kind); a new <paramref name="password"/> is sealed again, null keeps the old one.</summary>
    /// <returns>False when the person has no such account.</returns>
    public async Task<bool> UpdateAsync(Guid ownerId, Guid accountId, AccountDetails d, string? password, DateTimeOffset? checkedAt, CancellationToken ct)
    {
        var found = await db.ExecAsync("""
            update mail_account set name = $3, address = $4, imap_host = $5, imap_port = $6, smtp_host = $7, smtp_port = $8, checked_at = $9, secret = coalesce($10, secret), cleanup = $11, coupon_folder = $12, coupon_promos = $13,
              imap_security = $14, smtp_security = $15, user_name = $16, drafts_folder = $17, sent_folder = $18, trash_folder = $19, archive_folder = $20
            where owner_id = $1 and id = $2
            """, ct, ownerId, accountId, d.Name, d.Address, d.ImapHost, d.ImapPort, d.SmtpHost, d.SmtpPort, checkedAt, password is null ? null : box.Encrypt(password, accountId), d.Cleanup, d.CouponFolder, d.CouponPromos,
            d.ImapSecurity, d.SmtpSecurity, d.UserName, d.Folders.Drafts, d.Folders.Sent, d.Folders.Trash, d.Folders.Archive) > 0;
        if (found) Changed?.Invoke(accountId);
        return found;
    }

    /// <summary>Sets the time of the last check and nothing else.</summary>
    public async Task CheckedAsync(Guid ownerId, Guid accountId, DateTimeOffset at, CancellationToken ct)
    {
        if (await db.ExecAsync("update mail_account set checked_at = $3 where owner_id = $1 and id = $2", ct, ownerId, accountId, at) > 0) Changed?.Invoke(accountId);
    }

    /// <summary>Drops the copy of an account's mail: it now points at another mailbox, so nothing remembered belongs to it.</summary>
    public async Task ForgetCopyAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        await db.ExecAsync("""
            with headers as (delete from mail_header where owner_id = $1 and account_id = $2),
            texts as (delete from mail_text where owner_id = $1 and account_id = $2)
            delete from mail_sync where owner_id = $1 and account_id = $2
            """, ct, ownerId, accountId);

    public async Task<bool> RenameAsync(Guid ownerId, Guid accountId, string name, CancellationToken ct) =>
        await db.ExecAsync("update mail_account set name = $3 where owner_id = $1 and id = $2", ct, ownerId, accountId, name) > 0;

    /// <summary>Removes the account; its cache rows, waiting mail and proposals go with it (foreign keys).</summary>
    /// <returns>True when the person had this account (it is gone now).</returns>
    public async Task<bool> DeleteAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        var found = await db.ExecAsync("delete from mail_account where owner_id = $1 and id = $2", ct, ownerId, accountId) > 0;
        if (found) Changed?.Invoke(accountId);
        return found;
    }

    /// <summary>Every connected account whose owner's access holds (for the sync worker, the inbox watcher and the kept connections).</summary>
    public async Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) =>
        await db.QueryAsync($"select owner_id, id from mail_account where {Access.Holds("mail_account.owner_id")} order by owner_id, id", static r => new AccountRef(r.GetGuid(0), r.GetGuid(1)), ct);
}
