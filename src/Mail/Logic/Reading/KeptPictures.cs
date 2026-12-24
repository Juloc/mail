using System.Security.Cryptography;
using System.Text;
using Base.Accounts;
using Base.Data;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// The pictures fetched ahead and kept sealed on disk (decision 62): a row per picture in <c>mail_picture</c> (nothing of the mail: ids, the hash of the address, size and type) and a file of a random name, sealed with
/// <see cref="SecretBox"/> and bound to the person's id, so a file does not open for anyone else. They last <see cref="Keep"/>, a person has at most <see cref="PersonLimit"/> bytes (the oldest go first), and
/// with less than <see cref="FreeNeeded"/> free on the disk nothing is fetched ahead. A row that goes (expiry, bin, spam, mailbox or person removed) leaves its file's name in <c>mail_picture_gone</c>,
/// and <see cref="SweepAsync"/> deletes it.
/// </summary>
public sealed class KeptPictures(NpgsqlDataSource db, SecretBox box, TimeProvider clock, string folder, Func<long>? free = null, long personLimit = KeptPictures.PersonLimit)
{
    public const long PersonLimit = 1L << 30, FreeNeeded = 2L << 30;
    public static readonly TimeSpan Keep = TimeSpan.FromDays(14);

    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>Whether the disk has room for fetching ahead.</summary>
    public bool Room() => (free ?? Free)() >= FreeNeeded;

    private long Free()
    {
        Directory.CreateDirectory(Folder);
        return new DriveInfo(Folder).AvailableFreeSpace;
    }

    private static byte[] Hash(string address) => SHA256.HashData(Encoding.UTF8.GetBytes(address));

    private string At(string file) => Path.Combine(Folder, file);

    /// <summary>What is kept of these addresses of this person's mail: the picture, or null for one that gave none. An address that is not in the answer is not kept (or its file does not open).</summary>
    public async Task<IReadOnlyDictionary<string, OutsidePicture?>> OfAsync(Guid owner, Guid account, string mailId, IReadOnlyList<string> addresses, CancellationToken ct)
    {
        var found = new Dictionary<string, OutsidePicture?>(StringComparer.Ordinal);
        var rows = await db.QueryAsync("select address_hash, file, type from mail_picture where owner_id = $1 and account_id = $2 and gmail_id = $3 and expires_at > $4",
            static r => (Hash: Convert.ToHexString(r.GetFieldValue<byte[]>(0)), File: r.GetString(1), Type: r.GetString(2)), ct, owner, account, mailId, clock.GetUtcNow());
        if (rows.Count == 0) return found;
        var byHash = rows.ToDictionary(r => r.Hash, StringComparer.Ordinal);
        foreach (var address in addresses)
        {
            if (!byHash.TryGetValue(Convert.ToHexString(Hash(address)), out var row)) continue;
            if (row.File.Length == 0) { found[address] = null; continue; }
            try
            {
                if (box.DecryptBytes(await File.ReadAllBytesAsync(At(row.File), ct), owner) is { } data) found[address] = new OutsidePicture(data, row.Type);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* gone: it is fetched as if it were never kept */ }
        }
        return found;
    }

    /// <summary>The bytes of the pictures kept of one mail.</summary>
    public async Task<long> SizeOfAsync(Guid owner, Guid account, string mailId, CancellationToken ct) =>
        await db.ScalarAsync<long?>("select sum(size)::bigint from mail_picture where owner_id = $1 and account_id = $2 and gmail_id = $3", ct, owner, account, mailId) ?? 0;

    /// <summary>
    /// Keeps what was fetched for a mail. A row is written only while the mail's job is there and the mail is in no trash or spam folder, so what left meanwhile leaves nothing behind. Then the oldest of the person go
    /// until the limit holds.
    /// </summary>
    public async Task SaveAsync(Guid owner, Guid account, string mailId, IReadOnlyDictionary<string, OutsidePicture?> fetched, CancellationToken ct)
    {
        foreach (var (address, picture) in fetched)
        {
            var hash = Hash(address);
            var file = "";
            if (picture is not null)
            {
                file = RandomNumberGenerator.GetHexString(32, lowercase: true);
                await WriteAsync(file, box.EncryptBytes(picture.Data, owner), ct);
            }
            var now = clock.GetUtcNow();
            await db.ExecAsync("delete from mail_picture where owner_id = $1 and account_id = $2 and gmail_id = $3 and address_hash = $4", ct, owner, account, mailId, hash);
            var written = await db.ExecAsync("""
                insert into mail_picture (owner_id, account_id, gmail_id, address_hash, file, size, type, fetched_at, expires_at)
                select $1, $2, $3, $4, $5, $6, $7, $8, $9
                where exists (select 1 from mail_picture_job where owner_id = $1 and account_id = $2 and gmail_id = $3)
                  and not exists (select 1 from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id
                                  where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = $3 and s.role in ('trash', 'junk'))
                on conflict do nothing
                """, ct, owner, account, mailId, hash, file, (long)(picture?.Data.Length ?? 0), picture?.Type ?? "", now, now + Keep);
            if (written == 0 && file.Length > 0) File.Delete(At(file));
        }
        await db.ExecAsync("""
            delete from mail_picture p using (
                select account_id, gmail_id, address_hash, sum(size) over (order by fetched_at desc, account_id, gmail_id, address_hash) as held from mail_picture where owner_id = $1) o
            where p.owner_id = $1 and p.account_id = o.account_id and p.gmail_id = o.gmail_id and p.address_hash = o.address_hash and o.held > $2
            """, ct, owner, personLimit);
    }

    private async Task WriteAsync(string file, byte[] data, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(At(file), options);
        await stream.WriteAsync(data, ct);
    }

    /// <summary>Drops the rows that are over their time and deletes the files whose rows are gone.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        await db.ExecAsync("delete from mail_picture where expires_at <= $1", ct, clock.GetUtcNow());
        var gone = await db.QueryAsync("select file from mail_picture_gone", static r => r.GetString(0), ct);
        var deleted = new List<string>();
        foreach (var file in gone)
        {
            try { File.Delete(At(file)); }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            deleted.Add(file);
        }
        if (deleted.Count > 0) await db.ExecAsync("delete from mail_picture_gone where file = any($1)", ct, new object[] { deleted.ToArray() });
    }

    /// <summary>
    /// The clean-up of once a day: rows without their file and files without a row (a stop in the middle of keeping one) go. It must not run while something is being kept: the worker does both, one after the other.
    /// </summary>
    public async Task CleanAsync(CancellationToken ct)
    {
        var rows = await db.QueryAsync("select file from mail_picture where file <> ''", static r => r.GetString(0), ct);
        var lost = rows.Where(f => !File.Exists(At(f))).ToArray();
        if (lost.Length > 0) await db.ExecAsync("delete from mail_picture where file = any($1)", ct, new object[] { lost });
        await SweepAsync(ct);
        if (!Directory.Exists(Folder)) return;
        var known = (await db.QueryAsync("select file from mail_picture where file <> ''", static r => r.GetString(0), ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(Folder))
            if (!known.Contains(Path.GetFileName(path))) File.Delete(path);
    }

    /// <summary>
    /// Writes down the new inbox mails of a sync round as waiting for their pictures: only those that arrived after this came to the app and within the last day (a mail moved back into the inbox is not new), after a
    /// random wait of 1 to 10 minutes. Nothing is asked of anyone here, so the round is not held up.
    /// </summary>
    public static Task QueueAsync(NpgsqlDataSource db, TimeProvider clock, Guid owner, Guid account, IReadOnlyList<MailHeader> fresh, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var mails = fresh.Where(h => h.GmailId.Length > 0 && h.Arrived is { } at && at > now - TimeSpan.FromDays(1)).ToArray();
        if (mails.Length == 0) return Task.CompletedTask;
        return db.ExecAsync("""
            insert into mail_picture_job (owner_id, account_id, gmail_id, due_at)
            select $1, $2, i.id, $5 + make_interval(secs => 60 + floor(random() * 541)::int)
            from unnest($3::text[], $4::timestamptz[]) as i(id, arrived), mail_picture_since s
            where i.arrived > s.at
            on conflict do nothing
            """, ct, owner, account, mails.Select(h => h.GmailId).ToArray(), mails.Select(h => h.Arrived!.Value.ToUniversalTime()).ToArray(), now);
    }
}
