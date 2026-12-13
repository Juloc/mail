using Base.Accounts;
using Base.Data;
using Npgsql;

namespace Mail.Data.Mailbox;

/// <summary>Where a person's mailbox is. Never holds the app password: it stays sealed in the row and is opened only by <see cref="MailServerFactory"/>.</summary>
public sealed record MailAccount(Guid OwnerId, string Address, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, DateTimeOffset? CheckedAt);

/// <summary>A row with the sealed app password (nonce, tag and cipher text of <see cref="SecretBox"/>); for the factory only.</summary>
public sealed record SealedAccount(MailAccount Account, byte[] Secret);

/// <summary>
/// The connection of a person to their mailbox (table <c>mail_account</c>). The app password is sealed with <see cref="SecretBox.Encrypt"/> bound to the owner's id when it is saved; no method returns the
/// plain password, so it can leave only through the factory that connects with it (DATA-03: every statement names the owner).
/// </summary>
public sealed class AccountStore(NpgsqlDataSource db, SecretBox box)
{
    private const string Columns = "owner_id, address, imap_host, imap_port, smtp_host, smtp_port, checked_at";

    private static MailAccount Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6));

    public async Task<MailAccount?> GetAsync(Guid ownerId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns} from mail_account where owner_id = $1", Read, ct, ownerId)).FirstOrDefault();

    /// <summary>The row with its sealed password, for the factory.</summary>
    public async Task<SealedAccount?> GetSealedAsync(Guid ownerId, CancellationToken ct) =>
        (await db.QueryAsync($"select {Columns}, secret from mail_account where owner_id = $1", r => new SealedAccount(Read(r), r.GetFieldValue<byte[]>(7)), ct, ownerId)).FirstOrDefault();

    /// <summary>Writes the connection of the person (a new one replaces the old); the password is sealed here and not kept.</summary>
    public async Task SaveAsync(MailAccount account, string password, CancellationToken ct)
    {
        var sealedPassword = box.Encrypt(password, account.OwnerId);
        await db.ExecAsync("""
            insert into mail_account (owner_id, address, imap_host, imap_port, smtp_host, smtp_port, secret, checked_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8)
            on conflict (owner_id) do update set address = excluded.address, imap_host = excluded.imap_host, imap_port = excluded.imap_port,
                smtp_host = excluded.smtp_host, smtp_port = excluded.smtp_port, secret = excluded.secret, checked_at = excluded.checked_at
            """, ct, account.OwnerId, account.Address, account.ImapHost, account.ImapPort, account.SmtpHost, account.SmtpPort, sealedPassword, account.CheckedAt);
    }

    /// <returns>True when the person had a connection (it is gone now).</returns>
    public async Task<bool> DeleteAsync(Guid ownerId, CancellationToken ct) =>
        await db.ExecAsync("delete from mail_account where owner_id = $1", ct, ownerId) > 0;

    /// <summary>The people who have a mailbox connected (for the sync worker).</summary>
    public async Task<IReadOnlyList<Guid>> ConnectedOwnersAsync(CancellationToken ct) =>
        await db.QueryAsync("select owner_id from mail_account order by owner_id", static r => r.GetGuid(0), ct);
}
