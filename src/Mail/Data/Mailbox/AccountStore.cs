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

/// <summary>One connected Gmail account of a person. <see cref="SyncedAt"/> is the newest sync of any of its folders (only the list reads it; else null), <see cref="CheckedAt"/> only the last manual check. <see cref="Name"/> is the shown name ("Privat"). Never holds the app password: it stays sealed in the row and is opened only by <see cref="MailServerFactory"/>.</summary>
public sealed record MailAccount(Guid Id, Guid OwnerId, string Name, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, DateTimeOffset? CheckedAt, DateTimeOffset? SyncedAt = null, string Cleanup = Cleanup.Off,
    string CouponFolder = "", bool CouponPromos = false, IReadOnlyList<MailLabel>? Labels = null, int Unsent = 0)
{
    /// <summary>What a chip or a list shows: the name, else the address.</summary>
    public string Label => Name.Length > 0 ? Name : Address;
}

/// <summary>A label folder of an account (id as the server knows it, the name the person gave it): what the coupon source may be (S3).</summary>
public sealed record MailLabel(string Id, string Name);

/// <summary>What a person gives for an account (the password comes apart: it is sealed at once).</summary>
public sealed record AccountDetails(string Name, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, string Cleanup = Mail.Data.Mailbox.Cleanup.Off, string CouponFolder = "", bool CouponPromos = false);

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
    internal const string Columns = "id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, checked_at, cleanup, coupon_folder, coupon_promos";

    internal static MailAccount Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetString(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), Cleanup: r.GetString(9), CouponFolder: r.GetString(10), CouponPromos: r.GetBoolean(11));

    /// <summary>The columns of a list: <see cref="Columns"/> and the newest <c>mail_sync.synced_at</c> of the account (same owner, DATA-01), in one query.</summary>
    internal const string ListColumns = Columns + ", (select max(s.synced_at) from mail_sync s where s.owner_id = mail_account.owner_id and s.account_id = mail_account.id)";

    internal static MailAccount ReadListed(NpgsqlDataReader r) => Read(r) with { SyncedAt = r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12) };

    /// <summary>The person's accounts by name (then address), with the time of their last sync.</summary>
    public async Task<IReadOnlyList<MailAccount>> ListAsync(Guid ownerId, CancellationToken ct) =>
        await db.QueryAsync($"select {ListColumns} from mail_account where owner_id = $1 order by lower(name), lower(address), id", ReadListed, ct, ownerId);

    public async Task<MailAccount?> GetAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns} from mail_account where owner_id = $1 and id = $2", Read, ct, ownerId, accountId)).FirstOrDefault();

    /// <summary>Whether the folder is one of this account's labels in the sync cache (S3: the only folders a coupon source may be). Only the person's own account (DATA-03).</summary>
    public async Task<bool> HasLabelAsync(Guid ownerId, Guid accountId, string folderId, CancellationToken ct) =>
        (await db.QueryAsync("select 1 from mail_sync where owner_id = $1 and account_id = $2 and role = 'label' and folder_id = $3", static r => r.GetInt32(0), ct, ownerId, accountId, folderId)).Count > 0;

    /// <summary>The Gmail id Mail's copy knows under this number, or null when it knows no mail there. Only the person's own account (DATA-03).</summary>
    public async Task<string?> CachedGmailIdAsync(Guid ownerId, Guid accountId, string folderId, uint uid, CancellationToken ct) =>
        (await db.QueryAsync("select gmail_id from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = $4", static r => r.GetString(0), ct, ownerId, accountId, folderId, (long)uid)).FirstOrDefault();

    /// <summary>The row with its sealed password, for the factory: nothing for a person whose access does not hold.</summary>
    public async Task<SealedAccount?> GetSealedAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns}, secret from mail_account where owner_id = $1 and id = $2 and {Access.Holds("mail_account.owner_id")}", r => new SealedAccount(Read(r), r.GetFieldValue<byte[]>(12)), ct, ownerId, accountId)).FirstOrDefault();

    /// <summary>Connects a new account; the password is sealed here (bound to the new account's id) and not kept. The same address twice for one person is refused by the database (unique violation).</summary>
    public async Task<MailAccount> AddAsync(Guid ownerId, AccountDetails d, string password, DateTimeOffset? checkedAt, CancellationToken ct)
    {
        var id = Ids.New();
        await db.ExecAsync("""
            insert into mail_account (id, owner_id, name, address, imap_host, imap_port, smtp_host, smtp_port, secret, checked_at, cleanup, coupon_folder, coupon_promos)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
            """, ct, id, ownerId, d.Name, d.Address, d.ImapHost, d.ImapPort, d.SmtpHost, d.SmtpPort, box.Encrypt(password, id), checkedAt, d.Cleanup, d.CouponFolder, d.CouponPromos);
        Changed?.Invoke(id);
        return new MailAccount(id, ownerId, d.Name, d.Address, d.ImapHost, d.ImapPort, d.SmtpHost, d.SmtpPort, checkedAt, Cleanup: d.Cleanup, CouponFolder: d.CouponFolder, CouponPromos: d.CouponPromos);
    }

    /// <summary>Changes the details of an account; a new <paramref name="password"/> is sealed again, null keeps the old one.</summary>
    /// <returns>False when the person has no such account.</returns>
    public async Task<bool> UpdateAsync(Guid ownerId, Guid accountId, AccountDetails d, string? password, DateTimeOffset? checkedAt, CancellationToken ct)
    {
        var found = await db.ExecAsync("""
            update mail_account set name = $3, address = $4, imap_host = $5, imap_port = $6, smtp_host = $7, smtp_port = $8, checked_at = $9, secret = coalesce($10, secret), cleanup = $11, coupon_folder = $12, coupon_promos = $13
            where owner_id = $1 and id = $2
            """, ct, ownerId, accountId, d.Name, d.Address, d.ImapHost, d.ImapPort, d.SmtpHost, d.SmtpPort, checkedAt, password is null ? null : box.Encrypt(password, accountId), d.Cleanup, d.CouponFolder, d.CouponPromos) > 0;
        if (found) Changed?.Invoke(accountId);
        return found;
    }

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
