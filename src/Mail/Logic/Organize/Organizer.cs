using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Organize;

/// <summary>
/// F2: the writes that organize mail (PLAN section 4: the server first, the cache only after the server said yes). One method per kind of step; a service names the step, the roles it allows and what the Undo is.
/// Every statement names the owner (DATA-01); an account that is not the caller's is "not found". A fault of the mail server returns <c>mail.server_failed</c> before anything of the cache is touched.
/// The mailbox is opened only through <see cref="IMailServerFactory"/>. Takes the transaction of the service (it opens none).
/// </summary>
public static class Organizer
{
    /// <summary>The roles of a folder a mail may be moved into by hand or by the AI: the ordinary places and the person's labels (never a view like Starred, drafts or sent).</summary>
    private static readonly string[] TargetRoles = ["inbox", "trash", "junk", "label", "all"];

    public static Error ServerFailed => new(ErrorKind.BadGateway, "mail.server_failed", "The mailbox did not answer. Try again in a moment.");
    public static Error NotInTrash => Error.Conflict("organize.not_in_trash", "Only mail in the trash can be restored or deleted for good.");
    public static Error NotHere => Error.Conflict("organize.not_here", "This cannot be done with mail in this folder.");
    public static Error UndoGone => Error.Conflict("organize.undo_gone", "The mails cannot be found any more, so this cannot be taken back.");
    public static Error UndoNone => Error.NotFound("organize.undo_none", "There is nothing to take back (any more).");

    /// <summary>The mails of one call as the cache knows them, with the account and the role of their folder.</summary>
    public sealed record Prepared(MailAccount Account, string Folder, string Role, IReadOnlyList<Cached> Mails);

    public sealed record Cached(uint Uid, string GmailId, bool Seen, bool Starred);

    /// <summary>
    /// Checks the account is the caller's, the folder is one of it, and every UID is a mail of it in the cache (else the whole call is refused and nothing is touched).
    /// </summary>
    public static async ValueTask<Result<Prepared>> PrepareAsync(IServiceProvider services, SqlTx tx, Guid owner, MailSelection input, CancellationToken ct)
    {
        if (services.GetService(typeof(AccountStore)) is not AccountStore store) return MailAccess.NotConnected;
        var account = await store.GetAsync(owner, input.Account, ct);
        if (account is null) return MailAccess.AccountNotFound;
        var folder = input.Folder.Trim();
        var role = (await tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), ct, owner, account.Id, folder)).FirstOrDefault();
        if (role is null) return MailAccess.NoSuchFolder;
        var uids = input.Distinct();
        var mails = await tx.QueryAsync("select uid, gmail_id, seen, starred from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4) order by uid",
            static r => new Cached((uint)r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3)), ct, owner, account.Id, folder, uids.Select(u => (long)u).ToArray());
        if (mails.Count != uids.Count) return Error.NotFound("mail.not_found", "Some of these mails are not there (any more).");
        return new Prepared(account, folder, role, mails);
    }

    /// <summary>The id of the person's folder with this role in this account (the cache's), or null.</summary>
    public static async Task<string?> FolderOfRoleAsync(SqlTx tx, Guid owner, Guid account, string role, CancellationToken ct) =>
        (await tx.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = $3 order by folder_id limit 1", static r => r.GetString(0), ct, owner, account, role)).FirstOrDefault();

    /// <summary>The target of a move by hand or by the AI: a folder of this account in the cache with an ordinary role; never the folder the mails are in.</summary>
    public static async Task<Result<string>> TargetAsync(SqlTx tx, Guid owner, Prepared from, string target, CancellationToken ct)
    {
        target = target.Trim();
        var role = (await tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), ct, owner, from.Account.Id, target)).FirstOrDefault();
        if (role is null || !TargetRoles.Contains(role)) return MailAccess.NoSuchFolder;
        if (target == from.Folder) return Error.Invalid("organize.same_folder", "The mails are in this folder already.");
        return target;
    }

    /// <summary>Moves the mails on the server, then drops them from the cache's source folder (the sync brings them in the target) and remembers the Undo.</summary>
    public static async ValueTask<Result<Organized>> MoveAsync(IServiceProvider services, SqlTx tx, Guid owner, Prepared p, string target, TimeProvider clock, CancellationToken ct)
    {
        var uids = p.Mails.Select(m => m.Uid).ToArray();
        var done = await WithServerAsync(services, owner, p.Account.Id, (s, t) => s.MoveAsync(p.Folder, uids, target, t), ct);
        if (done is not null) return done;
        await tx.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4)", ct, owner, p.Account.Id, p.Folder, uids.Select(u => (long)u).ToArray());
        var id = Guid.NewGuid();
        await RememberAsync(tx, clock, id, owner, p.Account.Id, "move", p.Folder, target, null, uids, [.. p.Mails.Select(m => m.GmailId)], [], ct);
        return new Organized(id, uids.Length);
    }

    /// <summary>Sets read or star on the server, then in the cache; remembers the values before as the Undo.</summary>
    public static async ValueTask<Result<Organized>> FlagAsync(IServiceProvider services, SqlTx tx, Guid owner, Prepared p, string flag, bool value, TimeProvider clock, CancellationToken ct)
    {
        var uids = p.Mails.Select(m => m.Uid).ToArray();
        var seen = flag == "seen" ? value : (bool?)null;
        var starred = flag == "starred" ? value : (bool?)null;
        var done = await WithServerAsync(services, owner, p.Account.Id, (s, t) => s.SetFlagsAsync(p.Folder, uids, seen, starred, t), ct);
        if (done is not null) return done;
        await SetInCacheAsync(tx, owner, p.Account.Id, p.Folder, flag, value, uids, ct);
        var id = Guid.NewGuid();
        await RememberAsync(tx, clock, id, owner, p.Account.Id, "flag", p.Folder, null, flag, uids, [.. p.Mails.Select(m => m.GmailId)], [.. p.Mails.Select(m => flag == "seen" ? m.Seen : m.Starred)], ct);
        return new Organized(id, uids.Length);
    }

    /// <summary>Deletes the mails of the trash for good, on the server and then in the cache. No Undo.</summary>
    public static async ValueTask<Result<DeletedMails>> DeleteAsync(IServiceProvider services, SqlTx tx, Guid owner, Prepared p, CancellationToken ct)
    {
        var uids = p.Mails.Select(m => m.Uid).ToArray();
        var failed = await WithServerAsync(services, owner, p.Account.Id, (s, t) => s.DeleteAsync(p.Folder, uids, t), ct);
        if (failed is not null) return failed;
        await tx.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4)", ct, owner, p.Account.Id, p.Folder, uids.Select(u => (long)u).ToArray());
        return new DeletedMails(uids.Length);
    }

    /// <summary>Takes back what an action did (the id it answered): mails go back to their folder, flags to their values. Only the caller's own record; it is used up by the first Undo.</summary>
    public static async ValueTask<Result<None>> UndoAsync(IServiceProvider services, SqlTx tx, Guid owner, Guid id, CancellationToken ct)
    {
        var rows = (await tx.QueryAsync("select account_id, kind, folder_id, target_id, flag, uids, gmail_ids, before from mail_undo where owner_id = $1 and id = $2",
            static r => (Account: r.GetGuid(0), Kind: r.GetString(1), Folder: r.GetString(2), Target: r.IsDBNull(3) ? null : r.GetString(3), Flag: r.IsDBNull(4) ? null : r.GetString(4),
                Uids: r.GetFieldValue<long[]>(5), GmailIds: r.GetFieldValue<string[]>(6), Before: r.GetFieldValue<bool[]>(7)), ct, owner, id));
        if (rows.Count == 0) return UndoNone;
        var u = rows[0];
        Error? failed = null;
        if (u.Kind == "move")
        {
            uint[] back = [];
            failed = await WithServerAsync(services, owner, u.Account, async (s, t) =>
            {
                var inTarget = await s.HeadersBeforeAsync(u.Target!, uint.MaxValue, 200, t);
                back = [.. inTarget.Where(h => h.GmailId.Length > 0 && u.GmailIds.Contains(h.GmailId)).Select(h => h.Uid).Distinct()];
                if (back.Length > 0) await s.MoveAsync(u.Target!, back, u.Folder, t);
            }, ct);
            if (failed is null && back.Length == 0) return UndoGone;
        }
        else
        {
            var uids = u.Uids.Select(x => (uint)x).ToArray();
            failed = await WithServerAsync(services, owner, u.Account, async (s, t) =>
            {
                foreach (var value in new[] { true, false })
                {
                    var group = uids.Where((_, i) => u.Before[i] == value).ToArray();
                    if (group.Length == 0) continue;
                    await s.SetFlagsAsync(u.Folder, group, u.Flag == "seen" ? value : null, u.Flag == "starred" ? value : null, t);
                }
            }, ct);
            if (failed is null)
                for (var i = 0; i < uids.Length; i++) await SetInCacheAsync(tx, owner, u.Account, u.Folder, u.Flag!, u.Before[i], [uids[i]], ct);
        }
        if (failed is not null) return failed;
        await tx.ExecAsync("delete from mail_undo where owner_id = $1 and id = $2", ct, owner, id);
        return new None();
    }

    private static async Task SetInCacheAsync(SqlTx tx, Guid owner, Guid account, string folder, string flag, bool value, uint[] uids, CancellationToken ct) =>
        await tx.ExecAsync(flag == "seen"
            ? "update mail_header set seen = $5 where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4)"
            : "update mail_header set starred = $5 where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4)", ct, owner, account, folder, uids.Select(x => (long)x).ToArray(), value);

    private static async Task RememberAsync(SqlTx tx, TimeProvider clock, Guid id, Guid owner, Guid account, string kind, string folder, string? target, string? flag, uint[] uids, string[] gmailIds, bool[] before, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await tx.ExecAsync("delete from mail_undo where owner_id = $1 and created < $2", ct, owner, now.AddDays(-1));           // an Undo is for the moment after the action
        await tx.ExecAsync("insert into mail_undo (id, owner_id, account_id, kind, folder_id, target_id, flag, uids, gmail_ids, before, created) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)",
            ct, id, owner, account, kind, folder, target, flag, uids.Select(x => (long)x).ToArray(), gmailIds, before, now);
    }

    /// <summary>Opens the account's mailbox and runs the work; a fault of the server is <see cref="ServerFailed"/> (its words never leave), no mailbox is <c>mail.not_connected</c>. Null: it worked.</summary>
    private static async ValueTask<Error?> WithServerAsync(IServiceProvider services, Guid owner, Guid account, Func<IMailServer, CancellationToken, Task> work, CancellationToken ct)
    {
        try
        {
            var server = await MailAccess.OpenAsync(services, owner, account, ct);
            if (server is null) return MailAccess.NotConnected;
            await using (server) await work(server, ct);
            return null;
        }
        catch (MailServerException) { return ServerFailed; }
    }
}
