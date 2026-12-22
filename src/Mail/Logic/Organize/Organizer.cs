using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Sync;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Organize;

/// <summary>
/// F2: the writes that organize mail (PLAN section 4: the server first, the cache only after the server said yes). One method per kind of step; a service names the step, the roles it allows and what the Undo is.
/// Every statement names the owner (DATA-01); an account that is not the caller's is "not found". A fault of the mail server returns <c>mail.server_failed</c> before anything of the cache is touched.
/// The mailbox is opened only through <see cref="IMailServerFactory"/>. Takes the transaction of the service (it opens none).
/// A cached UID is never trusted by itself: a mail is found on the server by its mail id first (<see cref="IMailServer.FindAsync"/>).
/// This class is also the ONE way the rest of the app changes mail on the server (DECISIONS 36): the clean-up, its Undo and the move proposals use <see cref="MoveByIdAsync"/> and <see cref="MoveOrFindAsync"/>. Nothing else calls the server's
/// move, flag or delete, and a mail without a known id is never touched (<see cref="NoIdentity"/>).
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
    public static Error InTrash => Error.Conflict("organize.in_trash", "These mails are in the trash already.");
    public static Error MovedOn => Error.Conflict("organize.moved_on", "Not all of these mails are in this folder any more, so nothing was changed in the mailbox.");
    public static Error NoIdentity => Error.Conflict("organize.no_id", "A mail cannot be identified safely, so nothing was changed.");

    /// <summary>The cache rows of these mails in one folder, by their mail id. $1 owner, $2 account, $3 folder, $4 ids.</summary>
    private const string TheseRows = "owner_id = $1 and account_id = $2 and folder_id = $3 and gmail_id = any($4)";

    /// <summary>Takes mails that left a folder on the server out of the cache; the same four values as <see cref="TheseRows"/>.</summary>
    public const string ForgetSql = "delete from mail_header where " + TheseRows;

    /// <summary>What a move by mail id did: the ids moved now, and the ids that were not in the source but are in the target already (a first try whose answer was lost). <see cref="Checked"/> is false when the target could not be asked, so the rest is unknown.</summary>
    public sealed record ByIdMove(IReadOnlySet<string> Moved, IReadOnlySet<string> Already, bool Checked)
    {
        /// <summary>The ids that are in the target now.</summary>
        public string[] There => [.. Moved, .. Already];
    }

    /// <summary>
    /// Moves mails by their mail id: asks the server for the UIDs they have NOW in <paramref name="from"/> and moves those. Answers the ids that were moved; one that is not there is left alone (never the mail that has its old number).
    /// </summary>
    public static async Task<IReadOnlySet<string>> MoveByIdAsync(IMailServer server, string from, string to, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var wanted = IdsOf(ids);
        if (wanted.Length == 0) return new HashSet<string>();
        var found = await server.FindAsync(from, wanted, ct);
        if (found.Count > 0) await server.MoveAsync(from, [.. found.Values.Order()], to, ct);
        return found.Keys.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary><see cref="MoveByIdAsync"/>, then the ids that were not in the source are looked for in the target, so a second try changes nothing twice and can say so.</summary>
    public static async Task<ByIdMove> MoveOrFindAsync(IMailServer server, string from, string to, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var moved = await MoveByIdAsync(server, from, to, ids, ct);
        var rest = IdsOf(ids).Where(i => !moved.Contains(i)).ToArray();
        if (rest.Length == 0) return new ByIdMove(moved, new HashSet<string>(), true);
        try { return new ByIdMove(moved, (await server.FindAsync(to, rest, ct)).Keys.ToHashSet(StringComparer.Ordinal), true); }
        catch (MailServerException) when (moved.Count > 0) { return new ByIdMove(moved, new HashSet<string>(), false); }          // what is moved is written down
    }

    /// <summary>
    /// The cache after mails came back into a folder: their heads are written there (they are seen at once, not after the next sync) and they leave the folder they came from. A server fault only leaves the writing to the next sync.
    /// </summary>
    public static async Task CacheBackAsync(IMailServer server, SqlTx tx, Guid owner, Guid account, string from, string to, string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        List<MailHeader> heads = [];
        try { heads = await HeadersOfAsync(server, to, (await server.FindAsync(to, ids, ct)).Values, ct); }
        catch (MailServerException) { }          // they are back; the next sync brings their rows
        await tx.ExecAsync(ForgetSql, ct, owner, account, from, ids);
        if (heads.Count > 0) await tx.ExecAsync(SyncRound.UpsertSql, ct, SyncRound.UpsertArgs(owner, account, to, heads));
    }

    /// <summary>The mails of one call as the cache knows them, with the account and the role of their folder.</summary>
    public sealed record Prepared(MailAccount Account, string Folder, string Role, IReadOnlyList<Cached> Mails);

    public sealed record Cached(string GmailId, bool Seen, bool Starred);

    /// <summary>
    /// Checks the account is the caller's, the folder is one of it, and every UID is a mail of it in the cache (else the whole call is refused and nothing is touched).
    /// </summary>
    public static async ValueTask<Result<Prepared>> PrepareAsync(IServiceProvider services, ISqlRead tx, Guid owner, MailSelection input, CancellationToken ct)
    {
        if (services.GetService(typeof(AccountStore)) is not AccountStore store) return MailAccess.NotConnected;
        var account = await store.GetAsync(owner, input.Account, ct);
        if (account is null) return MailAccess.AccountNotFound;
        var folder = input.Folder.Trim();
        var role = (await tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), ct, owner, account.Id, folder)).FirstOrDefault();
        if (role is null) return MailAccess.NoSuchFolder;
        var uids = input.Distinct();
        var mails = await tx.QueryAsync("select gmail_id, seen, starred from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = any($4) order by uid",
            static r => new Cached(r.GetString(0), r.GetBoolean(1), r.GetBoolean(2)), ct, owner, account.Id, folder, uids.Select(u => (long)u).ToArray());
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
        var failed = await OnMailsAsync(services, owner, p, (s, uids, t) => s.MoveAsync(p.Folder, uids, target, t), ct);
        if (failed is not null) return failed;
        await tx.ExecAsync(ForgetSql, ct, Rows(owner, p.Account.Id, p.Folder, p.Mails));
        var id = Guid.NewGuid();
        await RememberAsync(tx, clock, id, owner, p.Account.Id, "move", p.Folder, target, null, p.Mails, [], ct);
        return new Organized(id, p.Mails.Count);
    }

    /// <summary>Sets read or star on the server, then in the cache; remembers the values before as the Undo.</summary>
    public static async ValueTask<Result<Organized>> FlagAsync(IServiceProvider services, SqlTx tx, Guid owner, Prepared p, string flag, bool value, TimeProvider clock, CancellationToken ct)
    {
        var seen = flag == "seen" ? value : (bool?)null;
        var starred = flag == "starred" ? value : (bool?)null;
        var failed = await OnMailsAsync(services, owner, p, (s, uids, t) => s.SetFlagsAsync(p.Folder, uids, seen, starred, t), ct);
        if (failed is not null) return failed;
        await SetInCacheAsync(tx, owner, p.Account.Id, p.Folder, flag, value, p.Mails, ct);
        var id = Guid.NewGuid();
        await RememberAsync(tx, clock, id, owner, p.Account.Id, "flag", p.Folder, null, flag, p.Mails, [.. p.Mails.Select(m => flag == "seen" ? m.Seen : m.Starred)], ct);
        return new Organized(id, p.Mails.Count);
    }

    /// <summary>Deletes the mails of the trash for good, on the server and then in the cache. No Undo.</summary>
    public static async ValueTask<Result<DeletedMails>> DeleteAsync(IServiceProvider services, SqlTx tx, Guid owner, Prepared p, CancellationToken ct)
    {
        var failed = await OnMailsAsync(services, owner, p, (s, uids, t) => s.DeleteAsync(p.Folder, uids, t), ct);
        if (failed is not null) return failed;
        await tx.ExecAsync(ForgetSql, ct, Rows(owner, p.Account.Id, p.Folder, p.Mails));
        return new DeletedMails(p.Mails.Count);
    }

    /// <summary>Takes back what an action did (the id it answered): mails go back to their folder, flags to their values. Only the caller's own record; it is used up by the first Undo that did something.</summary>
    public static async ValueTask<Result<Undone>> UndoAsync(IServiceProvider services, SqlTx tx, Guid owner, Guid id, CancellationToken ct)
    {
        var rows = (await tx.QueryAsync("select account_id, kind, folder_id, target_id, flag, gmail_ids, before from mail_undo where owner_id = $1 and id = $2",
            static r => new Step(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetFieldValue<string[]>(5), r.GetFieldValue<bool[]>(6)), ct, owner, id));
        if (rows.Count == 0) return UndoNone;
        var done = rows[0].Kind == "move" ? await UndoMoveAsync(services, tx, owner, rows[0], ct) : await UndoFlagAsync(services, tx, owner, rows[0], ct);
        if (done.Ok) await tx.ExecAsync("delete from mail_undo where owner_id = $1 and id = $2", ct, owner, id);
        return done;
    }

    /// <summary>One row of <c>mail_undo</c>.</summary>
    private sealed record Step(Guid Account, string Kind, string Folder, string? Target, string? Flag, string[] GmailIds, bool[] Before);

    // the mails are looked for in the target folder by their mail id, however old they are there; one that is back already (a first Undo whose answer was lost) counts as back
    private static async ValueTask<Result<Undone>> UndoMoveAsync(IServiceProvider services, SqlTx tx, Guid owner, Step u, CancellationToken ct)
    {
        var total = u.GmailIds.Length;
        var back = 0;
        var failed = await WithServerAsync(services, owner, u.Account, async (s, t) =>
        {
            var there = (await MoveOrFindAsync(s, u.Target!, u.Folder, u.GmailIds, t)).There;
            back = there.Length;
            await CacheBackAsync(s, tx, owner, u.Account, u.Target!, u.Folder, there, t);
        }, ct);
        if (failed is not null) return failed;
        return back == 0 ? UndoGone : Outcome(back, total);
    }

    private static async ValueTask<Result<Undone>> UndoFlagAsync(IServiceProvider services, SqlTx tx, Guid owner, Step u, CancellationToken ct)
    {
        var mails = u.GmailIds.Select((gmailId, i) => new Cached(gmailId, u.Flag == "seen" && u.Before[i], u.Flag == "starred" && u.Before[i])).ToArray();
        Cached[] done = [];
        var failed = await WithServerAsync(services, owner, u.Account, async (s, t) =>
        {
            var found = await s.FindAsync(u.Folder, IdsOf(u.GmailIds), t);
            var now = mails.Select(m => (Mail: m, Uid: found.GetValueOrDefault(m.GmailId))).Where(x => x.Uid != 0).ToArray();
            foreach (var value in new[] { true, false })
            {
                uint[] group = [.. now.Where(x => (u.Flag == "seen" ? x.Mail.Seen : x.Mail.Starred) == value).Select(x => x.Uid)];
                if (group.Length > 0) await s.SetFlagsAsync(u.Folder, group, u.Flag == "seen" ? value : null, u.Flag == "starred" ? value : null, t);
            }
            done = [.. now.Select(x => x.Mail)];
        }, ct);
        if (failed is not null) return failed;
        if (done.Length == 0) return UndoGone;
        foreach (var group in done.GroupBy(m => u.Flag == "seen" ? m.Seen : m.Starred))
            await SetInCacheAsync(tx, owner, u.Account, u.Folder, u.Flag!, group.Key, [.. group], ct);
        return Outcome(done.Length, mails.Length);
    }

    private static Undone Outcome(int back, int total) => new(back, total, back == total
        ? $"Taken back: {back} of {total} mails."
        : $"Only {back} of {total} mails could be taken back. The others could not be found any more.");

    private static string[] IdsOf(IEnumerable<string> ids) => [.. ids.Where(i => i.Length > 0).Distinct()];

    private static object?[] Rows(Guid owner, Guid account, string folder, IReadOnlyList<Cached> mails) => [owner, account, folder, IdsOf(mails.Select(m => m.GmailId))];

    /// <summary>
    /// Does the work on the server with the UIDs the mails have there NOW. When one of them is not in the folder, nothing is done, the rows of exactly the missing ones leave the cache and the answer is
    /// <see cref="MovedOn"/>: so a second try after a lost answer changes nothing. The rows are dropped on their own connection, because the service's transaction is rolled back with the error.
    /// A mail without a mail id (a server that offers none) is never named by its number: <see cref="NoIdentity"/>, and nothing is done.
    /// </summary>
    private static async ValueTask<Error?> OnMailsAsync(IServiceProvider services, Guid owner, Prepared p, Func<IMailServer, uint[], CancellationToken, Task> work, CancellationToken ct)
    {
        if (p.Mails.Any(m => m.GmailId.Length == 0)) return NoIdentity;
        string[] missing = [];
        var failed = await WithServerAsync(services, owner, p.Account.Id, async (s, t) =>
        {
            var ids = IdsOf(p.Mails.Select(m => m.GmailId));
            var found = await s.FindAsync(p.Folder, ids, t);
            missing = [.. ids.Where(i => !found.ContainsKey(i))];
            if (missing.Length == 0) await work(s, [.. found.Values.Order()], t);
        }, ct);
        if (failed is not null || missing.Length == 0) return failed;
        await services.GetRequiredService<DataSources>().Write.ExecAsync(ForgetSql, ct, owner, p.Account.Id, p.Folder, missing);
        return MovedOn;
    }

    /// <summary>The heads of exactly these UIDs of a folder, asked in pages from the lowest wanted upwards (a mail that was just moved in has its UID at the top).</summary>
    private static async Task<List<MailHeader>> HeadersOfAsync(IMailServer server, string folder, IEnumerable<uint> uids, CancellationToken ct)
    {
        var wanted = new SortedSet<uint>(uids);
        var headers = new List<MailHeader>();
        while (wanted.Count > 0)
        {
            var page = await server.HeadersAsync(folder, wanted.Min - 1, SyncRound.MaxNew, ct);
            headers.AddRange(page.Where(h => wanted.Contains(h.Uid)));
            var top = page.Count < SyncRound.MaxNew ? uint.MaxValue : page.Max(h => h.Uid);
            wanted.RemoveWhere(u => u <= top);
        }
        return headers;
    }

    private static async Task SetInCacheAsync(SqlTx tx, Guid owner, Guid account, string folder, string flag, bool value, IReadOnlyList<Cached> mails, CancellationToken ct) =>
        await tx.ExecAsync((flag == "seen" ? "update mail_header set seen = $5 where " : "update mail_header set starred = $5 where ") + TheseRows, ct, [.. Rows(owner, account, folder, mails), value]);

    private static async Task RememberAsync(SqlTx tx, TimeProvider clock, Guid id, Guid owner, Guid account, string kind, string folder, string? target, string? flag, IReadOnlyList<Cached> mails, bool[] before, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await tx.ExecAsync("delete from mail_undo where owner_id = $1 and created < $2", ct, owner, now.AddDays(-1));           // an Undo is for the moment after the action
        await tx.ExecAsync("insert into mail_undo (id, owner_id, account_id, kind, folder_id, target_id, flag, gmail_ids, before, created) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
            ct, id, owner, account, kind, folder, target, flag, mails.Select(m => m.GmailId).ToArray(), before, now);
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
