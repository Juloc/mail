using System.IO.Compression;
using System.Text.Json;
using Base.Accounts;
using Base.Data;
using Mail.Data.Mailbox;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// The texts of mails kept on the server (DECISIONS 71): text, HTML, the list of the files and the mail's own small pictures, never an attachment and never a picture from outside. Each mail is packed (Brotli), then sealed with
/// base's <see cref="SecretBox"/> bound to the person; account and mail id lie inside the seal and are compared on opening, so a row cannot be read under another. Read, starred and folder are not taken from here but from
/// Mail's copy. A row without bytes: the mail was too big or broken. No method lets a fault through that a reader would see, and none writes a text to a log.
/// </summary>
public sealed class MailTexts(NpgsqlDataSource db, SecretBox box, ILogger<MailTexts> log)
{
    public const int MostPictures = 300 * 1024, MostPacked = 2 * 1024 * 1024;

    private sealed record Sealed(Guid Account, string Id, ThreadMail Mail);

    private readonly SemaphoreSlim _new = new(0, 1);

    // a text is kept only while the mailbox keeps texts, its owner's access holds and Mail's copy knows the mail: what was removed meanwhile is not written back
    private static readonly string KeepSql = $"""
        insert into mail_text (owner_id, account_id, gmail_id, sealed, size)
        select $1, $2, $3, $4, $5
        where exists (select 1 from mail_account a where a.owner_id = $1 and a.id = $2 and a.keep_texts and {Access.Holds("a.owner_id")})
          and exists (select 1 from mail_header h where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = $3)
        on conflict (account_id, gmail_id) do update set sealed = excluded.sealed, size = excluded.size, stored_at = now() where mail_text.owner_id = excluded.owner_id
        """;

    /// <summary>The kept mails of these ids; one that cannot be opened (another key, moved to another row, damaged) is left out and read from the mailbox.</summary>
    public async Task<IReadOnlyList<ThreadMail>> GetAsync(Guid owner, Guid account, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await db.QueryAsync("""
            select t.gmail_id, t.sealed from mail_text t join mail_account a on a.id = t.account_id and a.owner_id = t.owner_id and a.keep_texts
            where t.owner_id = $1 and t.account_id = $2 and t.gmail_id = any($3) and t.sealed is not null
            """, static r => (Id: r.GetString(0), Bytes: r.GetFieldValue<byte[]>(1)), ct, owner, account, ids.ToArray());
        var mails = new List<ThreadMail>(rows.Count);
        foreach (var (id, bytes) in rows)
            if (Open(owner, account, id, bytes) is { } mail) mails.Add(mail);
        return mails;
    }

    /// <summary>Puts into memory what is kept whole and memory does not hold; answers how many. A mail without all of its pictures is not at hand (DECISIONS 70): the mailbox is asked for it.</summary>
    public async Task<int> FillAsync(MailMemory memory, Guid owner, Guid account, IEnumerable<string> ids, CancellationToken ct)
    {
        var mails = await GetAsync(owner, account, [.. ids.Where(id => memory.Get(owner, account, id) is null)], ct);
        var whole = 0;
        foreach (var mail in mails.Where(m => !m.Partial)) { memory.Put(owner, account, mail); whole++; }
        return whole;
    }

    public async Task PutAsync(Guid owner, Guid account, ThreadMail mail, CancellationToken ct)
    {
        var id = mail.Header.GmailId;
        if (id.Length == 0) return;
        try
        {
            var packed = mail.TooBig ? null : Pack(new Sealed(account, id, Trim(mail)));
            if (packed is { Length: > MostPacked }) packed = null;
            var sealedBytes = packed is null ? null : box.EncryptBytes(packed, owner);
            await db.ExecAsync(KeepSql, ct, owner, account, id, sealedBytes, packed?.Length ?? 0);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("Keeping a text of account {Account} did not work: {Code}", account, e.GetType().Name); }
    }

    /// <summary>Notes a mail that cannot be taken, so it is not asked for again.</summary>
    public Task SkipAsync(Guid owner, Guid account, string id, CancellationToken ct) => db.ExecAsync(KeepSql, ct, owner, account, id, null, 0);

    /// <summary>
    /// Drops the texts of mails that are in no folder Mail knows any more. Only when every folder of the account has been copied to its end: before that a moved mail could still be on its way. A text dropped too early is only
    /// fetched again.
    /// </summary>
    public Task<int> SweepAsync(Guid owner, Guid account, CancellationToken ct) => db.ExecAsync("""
        delete from mail_text t where t.owner_id = $1 and t.account_id = $2
          and not exists (select 1 from mail_header h where h.owner_id = $1 and h.account_id = $2 and h.gmail_id = t.gmail_id)
          and not exists (select 1 from mail_sync s where s.owner_id = $1 and s.account_id = $2 and not s.complete)
        """, ct, owner, account);

    public Task<int> ForgetAsync(Guid owner, Guid account, CancellationToken ct) => db.ExecAsync("delete from mail_text where owner_id = $1 and account_id = $2", ct, owner, account);

    /// <summary>Nothing stays of a person whose access does not hold (the access hook does the same at once; this takes what was written in the same moment).</summary>
    public Task<int> ForgetEndedAsync(CancellationToken ct) => db.ExecAsync($"delete from mail_text t where not {Access.Holds("t.owner_id")}", ct);

    /// <summary>New mail is in Mail's copy: whoever fills looks again now.</summary>
    public void Wake()
    {
        try { _new.Release(); }
        catch (SemaphoreFullException) { /* it is woken already */ }
    }

    public Task<bool> WaitForNewAsync(TimeSpan most, CancellationToken ct) => _new.WaitAsync(most, ct);

    // the pictures of the mail as far as they fit; a state the copy holds is not kept
    private static ThreadMail Trim(ThreadMail mail)
    {
        var pictures = new List<InlinePicture>();
        var used = 0;
        foreach (var p in mail.Pictures)
            if (used + p.Data.Length <= MostPictures) { pictures.Add(p); used += p.Data.Length; }
        return mail with { Pictures = pictures, Partial = mail.Partial || pictures.Count < mail.Pictures.Count, Header = mail.Header with { FolderId = "", Uid = 0 } };
    }

    private static byte[] Pack(Sealed value)
    {
        using var to = new MemoryStream();
        using (var packer = new BrotliStream(to, CompressionLevel.Optimal, leaveOpen: true)) JsonSerializer.Serialize(packer, value);
        return to.ToArray();
    }

    private ThreadMail? Open(Guid owner, Guid account, string id, byte[] bytes)
    {
        try
        {
            if (box.DecryptBytes(bytes, owner) is not { } packed) return null;
            using var from = new BrotliStream(new MemoryStream(packed), CompressionMode.Decompress);
            return JsonSerializer.Deserialize<Sealed>(from) is { } s && s.Account == account && s.Id == id && s.Mail.Header.GmailId == id ? s.Mail : null;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException)
        {
            log.LogWarning("A kept text of account {Account} cannot be read: {Code}", account, e.GetType().Name);
            return null;
        }
    }
}
