using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Sync;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Organize;

/// <summary>
/// F2: the writes that organize mail (PLAN section 4: the server first, the cache only after the server said yes). One method per kind of step; a service names the step, the folders it allows and what the Undo is.
/// Every statement names the owner (DATA-01); an account that is not the caller's is "not found". A fault of the mail server returns <c>mail.server_failed</c>.
/// The mailbox is opened only through <see cref="IMailServerFactory"/>. Takes the transaction of the service (it opens none).
/// A mail is named by its lasting id and found on the server by it (<see cref="IMailServer.FindAsync"/>), never by a remembered UID.
/// This class is also the ONE way the rest of the app changes mail on the server (DECISIONS 36): the clean-up, its Undo and the move proposals use <see cref="MoveMailsAsync"/> and <see cref="MoveOrFindAsync"/>. Nothing else calls the server's
/// move, flag or delete, and a mail without a known id is never touched (<see cref="NoIdentity"/>).
/// Three things are written on a connection of their own, before the server is asked or whatever becomes of the service's transaction: the mails the clean-up never judges (<see cref="KeepInInboxAsync"/>), the record of a move that was tried
/// (<c>mail_move_try</c>, so a later try knows a lost answer was its own move) and the dropping of rows of mails that are gone.
/// </summary>
public static class Organizer
{
    /// <summary>The roles of a folder a mail may be moved into by hand or by the AI: the ordinary places and the person's labels (never a view like All Mail, Starred, drafts or sent; archive_mail is the way into All Mail).</summary>
    private static readonly string[] TargetRoles = ["inbox", "trash", "junk", "label", "archive"];

    /// <summary>The step of a tried move made on the lists or by the list tools.</summary>
    public static readonly Guid ListStep = Guid.Empty;

    /// <summary>The step of a tried move of the automatic clean-up.</summary>
    public static readonly Guid CleanUpStep = new("00000000-0000-4000-8000-00000000c1ea");

    public static Error ServerFailed => new(ErrorKind.BadGateway, "mail.server_failed", "The mailbox did not answer. Try again in a moment.");
    public static Error NotInTrash => Error.Conflict("organize.not_in_trash", "Only mail in the trash can be restored or deleted for good.");
    public static Error GoneFromTrash => Error.Conflict("organize.gone_from_trash", "These mails are not in the trash any more.");
    public static Error NoArchive => Error.Invalid("organize.no_archive", "Mail knows no archive folder in this mailbox. Gmail: Settings, Labels, All Mail, Show in IMAP. Else: choose the folder in the mailbox's settings.");
    public static Error DeleteOff => Error.NotFound("organize.delete_off", "Deleting for good is switched off.");
    public static Error NoTrash => Error.Conflict("organize.no_trash", "Mail knows no trash in this mailbox, so nothing can be moved there or deleted. Gmail: under Labels switch on \"Show in IMAP\" for the trash. Else: choose the folder in the mailbox's settings.");
    public static Error NotHere => Error.Conflict("organize.not_here", "This cannot be done with mail in this folder.");
    public static Error UndoGone => Error.Conflict("organize.undo_gone", "The mails cannot be found any more, so this cannot be taken back.");
    public static Error UndoNone => Error.NotFound("organize.undo_none", "There is nothing to take back (any more).");
    public static Error InTrash => Error.Conflict("organize.in_trash", "These mails are in the trash already.");
    public static Error MovedOn => Error.Conflict("organize.moved_on", "These mails are not in this folder any more.");
    public static Error MoreThanSaid => Error.Conflict("organize.more_than_said", "There is more of a mail in the folder than the question said. Nothing was changed: ask again.");
    public static Error NoIdentity => Error.Conflict("organize.no_id", "A mail cannot be identified safely, so nothing was changed.");

    /// <summary>Takes mails that left a folder on the server out of the cache. $1 owner, $2 account, $3 folder, $4 ids.</summary>
    public const string ForgetSql = "delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and gmail_id = any($4)";

    /// <summary>The same in every folder of the account: the trash and spam take every label off. $1 owner, $2 account, $3 ids.</summary>
    private const string ForgetEverywhereSql = "delete from mail_header where owner_id = $1 and account_id = $2 and gmail_id = any($3)";

    private const string ForgetTriesSql = "delete from mail_move_try where owner_id = $1 and account_id = $2 and from_id = $3 and to_id = $4 and gmail_id = any($5)";

    /// <summary>IMAP's one folder with a fixed name.</summary>
    public const string Inbox = "INBOX";

    public static bool IsInbox(string folder) => string.Equals(folder, Inbox, StringComparison.OrdinalIgnoreCase);

    /// <summary>The numbers of every copy of these mails (<see cref="IMailServer.FindAsync"/>), lowest first.</summary>
    public static uint[] Uids(IReadOnlyDictionary<string, IReadOnlyList<uint>> found, IEnumerable<string> ids) => [.. ids.SelectMany(i => found[i]).Order()];

    /// <summary>How many more mails than ids these are: the further copies of a mail that lies more than once in the folder. A count of what was done on the server takes them in.</summary>
    public static int Copies(IReadOnlyDictionary<string, IReadOnlyList<uint>> found, IEnumerable<string> ids) => ids.Sum(i => found[i].Count - 1);

    /// <summary>
    /// The one way a read or star mark is set at the server: the numbers are asked by the mails' ids right before. Answers the ids that were found (and so changed) with their numbers.
    /// <paramref name="before"/> sees them before anything is changed (the values an Undo puts back).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<uint>>> SetFlagsByIdAsync(IMailServer server, string folder, IReadOnlyList<string> ids, bool? seen, bool? starred, CancellationToken ct,
        Func<IReadOnlyDictionary<string, IReadOnlyList<uint>>, Task>? before = null)
    {
        var found = await server.FindAsync(folder, ids, ct);
        if (found.Count == 0) return found;
        if (before is not null) await before(found);
        await server.SetFlagsAsync(folder, Uids(found, found.Keys), seen, starred, ct);
        return found;
    }

    /// <summary>The one way a read mark goes into the copy, with the unread numbers of the folders: a flag is the mail's own on Gmail, whatever folder it is seen in. $1 owner, $2 account, $3 ids, $4 read.</summary>
    public const string SeenSql = """
        with changed as (update mail_header set seen = $4 where owner_id = $1 and account_id = $2 and gmail_id = any($3) and seen <> $4 returning folder_id)
        update mail_sync s set unread = greatest(s.unread + case when $4 then -c.n else c.n end, 0) from (select folder_id, count(*)::int as n from changed group by folder_id) c
        where s.owner_id = $1 and s.account_id = $2 and s.folder_id = c.folder_id
        """;

    private const string StarredSql = "update mail_header set starred = $4 where owner_id = $1 and account_id = $2 and gmail_id = any($3)";

    /// <summary>Takes, for one writer each, every folder whose copy a step on these mails can touch: the ones <paramref name="also"/> names and the ones Mail's copy holds the mails in (<see cref="SyncRound.HoldAsync"/>).</summary>
    public static async Task<IDisposable> HoldAsync(SyncRound round, NpgsqlDataSource db, Guid owner, Guid account, IReadOnlyList<string> ids, IEnumerable<string> also, CancellationToken ct)
    {
        var holding = await db.QueryAsync("select distinct folder_id from mail_header where owner_id = $1 and account_id = $2 and gmail_id = any($3)", static r => r.GetString(0), ct, owner, account, ids.ToArray());
        return await round.HoldAsync(account, holding.Concat(also), ct);
    }

    private static Task<IDisposable> HoldAsync(IServiceProvider services, Guid owner, Guid account, IReadOnlyList<string> ids, IEnumerable<string> also, CancellationToken ct) =>
        HoldAsync(services.GetRequiredService<SyncRound>(), services.GetRequiredService<DataSources>().Write, owner, account, ids, also, ct);

    /// <summary>One move: whose mailbox, from where to where. <paramref name="FromAll"/>: the source is All Mail, which holds every mail outside trash and spam, so a mail found there may have been in the target all along.</summary>
    public sealed record Route(NpgsqlDataSource Db, Guid Owner, Guid Account, string From, string To, bool FromAll = false)
    {
        /// <summary>Set for a step a question came before: it moves nothing when the source holds more than the question said.</summary>
        public Questions? Questions { get; init; }
    }

    /// <summary>What a move did with each id. The values are the labels the mail had before it was moved.</summary>
    public sealed class Moving
    {
        /// <summary>Moved by this call.</summary>
        public Dictionary<string, string[]> Moved { get; } = new(StringComparer.Ordinal);

        /// <summary>Moved by an earlier try of the same step whose answer or record was lost: it is in the target, and this step's to take back.</summary>
        public Dictionary<string, string[]> Earlier { get; } = new(StringComparer.Ordinal);

        /// <summary>In the target without this step: somebody else put it there. Nothing moved, nothing to take back.</summary>
        public HashSet<string> Already { get; } = new(StringComparer.Ordinal);

        /// <summary>Nothing was moved: the source holds more than the question before the step said.</summary>
        public bool MoreThanSaid { get; set; }

        /// <summary>The further copies of the mails that were moved by this call (<see cref="Copies"/>).</summary>
        public int Further { get; set; }

        /// <summary>Neither in the source nor in the target.</summary>
        public HashSet<string> Gone { get; } = new(StringComparer.Ordinal);

        /// <summary>False when the target could not be asked after something was moved: what was not in the source is then unknown.</summary>
        public bool Checked { get; set; } = true;

        /// <summary>What this step moved, now or earlier: what its Undo takes back.</summary>
        public Dictionary<string, string[]> Ours => new(Moved.Concat(Earlier), StringComparer.Ordinal);

        /// <summary>The ids that are in the target now.</summary>
        public string[] There => [.. Moved.Keys, .. Earlier.Keys, .. Already];
    }

    /// <summary>
    /// Moves mails by their id: asks the server for the UIDs they have NOW in the source and moves those, after writing down their labels and that the move is being tried. One that is not in the source is looked for in the target.
    /// A move into the inbox is the person's: the clean-up never judges these mails (DECISIONS 26, 36). <paramref name="step"/> names the step each id belongs to.
    /// </summary>
    public static async Task<Moving> MoveMailsAsync(IMailServer server, Route r, IReadOnlyList<string> ids, Func<string, Guid> step, CancellationToken ct, bool partly = false)
    {
        var result = new Moving();
        var wanted = IdsOf(ids);
        if (wanted.Length == 0) return result;
        if (IsInbox(r.To)) await KeepInInboxAsync(r.Db, r.Owner, r.Account, wanted, ct);
        var found = await server.FindAsync(r.From, wanted, ct);
        if (r.Questions?.MoreThanSaid(r.Owner, r.Account, r.From, found) == true)
        {
            result.MoreThanSaid = true;
            return result;
        }
        var move = wanted.Where(found.ContainsKey).ToList();
        if (r.FromAll && move.Count > 0)
        {
            var there = await server.FindAsync(r.To, move, ct);
            if (there.Count > 0) await ClassifyAsync(result, r, [.. move.Where(there.ContainsKey)], step, ct);
            move.RemoveAll(there.ContainsKey);
        }
        if (move.Count > 0)
        {
            var uids = Uids(found, move);
            var labels = await server.LabelsAsync(r.From, uids, ct);
            var before = move.ToDictionary(i => i, i => found[i].SelectMany(u => labels.GetValueOrDefault(u) ?? []).Distinct().ToArray(), StringComparer.Ordinal);
            await RememberTriesAsync(r, before, step, ct);
            try { await server.MoveAsync(r.From, uids, r.To, ct); }
            catch (MailServerException)
            {
                await DropFailedTriesAsync(server, r, move, ct);
                var went = partly ? await WentAsync(server, r, move, ct) : [];
                if (went.Count == 0) throw;
                foreach (var id in went) result.Moved[id] = before[id];
                result.Further = Copies(found, went);
                result.Checked = false;          // the rest is where it was: said as not done
                return result;
            }
            foreach (var id in move) result.Moved[id] = before[id];
            result.Further = Copies(found, move);
        }
        var rest = wanted.Where(i => !found.ContainsKey(i)).ToArray();
        if (rest.Length == 0) return result;
        try { await LookAsync(result, server, r, rest, step, ct); }
        catch (Exception e) when (result.Moved.Count > 0 && e is MailServerException or OperationCanceledException) { result.Checked = false; }          // what is moved is written down
        return result;
    }

    /// <summary>Says where mails are that are not in the source (any more): in the target (moved by an earlier try of this step, or by somebody else) or in neither. Moves nothing.</summary>
    public static async Task LookAsync(Moving result, IMailServer server, Route r, IReadOnlyList<string> ids, Func<string, Guid> step, CancellationToken ct)
    {
        var there = await server.FindAsync(r.To, ids, ct);
        foreach (var id in ids.Where(i => !there.ContainsKey(i))) result.Gone.Add(id);
        await ClassifyAsync(result, r, [.. ids.Where(there.ContainsKey)], step, ct);
    }

    private static async Task ClassifyAsync(Moving result, Route r, string[] there, Func<string, Guid> step, CancellationToken ct)
    {
        if (there.Length == 0) return;
        var tried = await r.Db.QueryAsync("select step, gmail_id, labels from mail_move_try where owner_id = $1 and account_id = $2 and from_id = $3 and to_id = $4 and gmail_id = any($5) and made > now() - interval '1 day'",
            static x => (Step: x.GetGuid(0), Id: x.GetString(1), Labels: x.GetFieldValue<string[]>(2)), ct, r.Owner, r.Account, r.From, r.To, there);
        foreach (var id in there)
        {
            var mine = step(id);
            if (tried.FirstOrDefault(t => t.Id == id && t.Step == mine) is { Labels: { } labels }) result.Earlier[id] = labels;
            else result.Already.Add(id);
        }
    }

    private static async Task RememberTriesAsync(Route r, Dictionary<string, string[]> before, Func<string, Guid> step, CancellationToken ct)
    {
        await r.Db.ExecAsync("delete from mail_move_try where owner_id = $1 and made < now() - interval '1 day'", ct, r.Owner);
        foreach (var (id, labels) in before)
            await r.Db.ExecAsync("""
                insert into mail_move_try (owner_id, account_id, step, from_id, to_id, gmail_id, labels) values ($1, $2, $3, $4, $5, $6, $7)
                on conflict (account_id, step, from_id, to_id, gmail_id) do update set labels = excluded.labels, made = now()
                """, ct, r.Owner, r.Account, step(id), r.From, r.To, id, labels);
    }

    // which mails of a failed move are in the target all the same: gone from the source and found there. When the server cannot say, none
    private static async Task<IReadOnlyCollection<string>> WentAsync(IMailServer server, Route r, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (r.FromAll) return [];
        try
        {
            var still = await server.FindAsync(r.From, ids, ct);
            string[] left = [.. ids.Where(i => !still.ContainsKey(i))];
            // none left in the source: a lost answer, not a refusal, and the next try finds them (as for any other fault)
            return still.Count == 0 || left.Length == 0 ? [] : [.. (await server.FindAsync(r.To, left, ct)).Keys];
        }
        catch (MailServerException) { return []; }
    }

    /// <summary>After a move that failed: a mail that is still in the source was not moved, so its record goes (else a later move by somebody else would count as ours). When the server cannot say, the record stays.</summary>
    private static async Task DropFailedTriesAsync(IMailServer server, Route r, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (r.FromAll) return;          // All Mail holds a mail whether it was moved or not
        try
        {
            var still = await server.FindAsync(r.From, ids, ct);
            if (still.Count > 0) await r.Db.ExecAsync(ForgetTriesSql, ct, r.Owner, r.Account, r.From, r.To, still.Keys.ToArray());
        }
        catch (MailServerException) { }
    }

    /// <summary>The record of a tried move goes once the move is written down; in the caller's transaction, so it stays when that fails.</summary>
    public static async Task ForgetTriesAsync(SqlTx tx, Route r, string[] ids, CancellationToken ct) => await tx.ExecAsync(ForgetTriesSql, ct, r.Owner, r.Account, r.From, r.To, ids);

    /// <summary>These mails are never judged by the clean-up (again): the app brought them into the inbox.</summary>
    public static Task KeepInInboxAsync(NpgsqlDataSource db, Guid owner, Guid account, string[] ids, CancellationToken ct) =>
        db.ExecAsync("insert into mail_tidy_leave (owner_id, account_id, gmail_id) select $1, $2, i from unnest($3::text[]) i where i <> '' on conflict do nothing", ct, owner, account, ids);

    /// <summary>For an Undo: moves the mails back by their id and finds the ones that are back already (a first try whose answer was lost). Moves into the inbox are remembered like any other (<see cref="KeepInInboxAsync"/>).</summary>
    public static async Task<(IReadOnlySet<string> Moved, string[] There, bool Checked, int Further)> MoveOrFindAsync(NpgsqlDataSource db, Guid owner, Guid account, IMailServer server, string from, string to, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var wanted = IdsOf(ids);
        if (IsInbox(to)) await KeepInInboxAsync(db, owner, account, wanted, ct);
        var found = await server.FindAsync(from, wanted, ct);
        // All Mail holds a mail whether it is back or not: out of it, the target is asked first
        var back = found.Count > 0 && (await server.RolesAsync(ct)).GetValueOrDefault(from) == "all" ? (await server.FindAsync(to, [.. found.Keys], ct)).Keys.ToHashSet(StringComparer.Ordinal) : [];
        var moved = found.Keys.Where(i => !back.Contains(i)).ToHashSet(StringComparer.Ordinal);
        if (moved.Count > 0) await server.MoveAsync(from, Uids(found, moved), to, ct);
        var further = Copies(found, moved);
        var rest = wanted.Where(i => !found.ContainsKey(i)).ToArray();
        if (rest.Length == 0) return (moved, [.. moved, .. back], true, further);
        try { return (moved, [.. moved, .. back, .. (await server.FindAsync(to, rest, ct)).Keys], true, further); }
        catch (MailServerException) when (moved.Count > 0) { return (moved, [.. moved, .. back], false, further); }
    }

    /// <summary>A label of the person's own, not one of Gmail's system labels.</summary>
    private static bool OwnLabel(string label) => !label.StartsWith('\\');

    /// <summary>What an Undo can put back: the person's labels, the inbox and "important" (starred is a flag; sent, drafts, trash and spam are not set as labels).</summary>
    private static bool Restorable(string label) => OwnLabel(label) || label is "\\Inbox" or "\\Important";

    /// <summary>
    /// Gives mails that an Undo moved back into <paramref name="folder"/> the labels they had before and do not have now. Answers what was put on (null when the mailbox did not answer: run the Undo again).
    /// </summary>
    public static async Task<IReadOnlySet<string>?> GiveBackLabelsAsync(NpgsqlDataSource db, Guid owner, Guid account, IMailServer server, string folder, IReadOnlyDictionary<string, string[]> before, CancellationToken ct)
    {
        var given = new HashSet<string>(StringComparer.Ordinal);
        var wanted = before.Where(x => x.Value.Any(Restorable)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        if (wanted.Count == 0) return given;
        try
        {
            var found = await server.FindAsync(folder, [.. wanted.Keys], ct);
            var now = await server.LabelsAsync(folder, Uids(found, found.Keys), ct);
            var missing = found.SelectMany(f => f.Value.Select(uid => (Id: f.Key, Uid: uid, Labels: wanted[f.Key].Where(Restorable).Except(now.TryGetValue(uid, out var has) ? has : []).Order(StringComparer.Ordinal).ToArray())))
                .Where(x => x.Labels.Length > 0).ToList();
            var intoInbox = missing.Where(x => x.Labels.Contains("\\Inbox")).Select(x => x.Id).ToArray();
            if (intoInbox.Length > 0) await KeepInInboxAsync(db, owner, account, intoInbox, ct);
            foreach (var group in missing.GroupBy(x => string.Join('\n', x.Labels), StringComparer.Ordinal))
            {
                await server.AddLabelsAsync(folder, [.. group.Select(x => x.Uid).Order()], group.First().Labels, ct);
                given.UnionWith(group.First().Labels);
            }
            return given;
        }
        catch (MailServerException) { return null; }
    }

    /// <summary>
    /// The cache after mails came back into a folder: their heads are written there (they are seen at once, not after the next sync) and they leave the folder they came from. Nothing is written for a folder Mail's copy does not keep
    /// (All Mail). A server fault only leaves the writing to the next sync.
    /// </summary>
    public static async Task CacheBackAsync(IMailServer server, SqlTx tx, Guid owner, Guid account, string from, string to, string[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        if (from != to) await tx.ExecAsync(ForgetSql, ct, owner, account, from, ids);
        if ((await tx.QueryAsync("select 1 from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetInt32(0), ct, owner, account, to)).Count == 0) return;
        IReadOnlyList<MailHeader> heads = [];
        try
        {
            var there = await server.FindAsync(to, ids, ct);
            heads = await server.HeadersOfAsync(to, Uids(there, there.Keys), ct);
        }
        catch (MailServerException) { }          // they are back; the next sync brings their rows
        if (heads.Count > 0) await tx.ExecAsync(SyncRound.UpsertSql, ct, SyncRound.UpsertArgs(owner, account, to, heads));
    }

    /// <summary>One call of an action: the caller's account, the folder with its role, the ids, and the mailbox (opened when first needed, closed with this).</summary>
    public sealed class Prepared(IServiceProvider services, Guid owner, MailAccount account, string folder, string role, string[] ids) : IAsyncDisposable
    {
        private IMailServer? _server;

        public Guid Owner { get; } = owner;
        public MailAccount Account { get; } = account;
        public string Folder { get; } = folder;
        public string Role { get; } = role;
        public string[] Ids { get; } = ids;

        /// <summary>The mailbox, or null when there is none behind the account.</summary>
        public async Task<IMailServer?> ServerAsync(CancellationToken ct) => _server ??= await MailAccess.OpenAsync(services, Owner, Account.Id, ct);

        public async ValueTask DisposeAsync() { if (_server is not null) await _server.DisposeAsync(); }
    }

    /// <summary>
    /// Checks the account is the caller's and the folder is one of it: from Mail's copy, or, for a folder it does not keep (All Mail, where search_mail finds mail on Gmail), from the mailbox's own list.
    /// Whether the mails are there is asked by the action itself, on the server.
    /// </summary>
    public static async ValueTask<Result<Prepared>> PrepareAsync(IServiceProvider services, ISqlRead tx, Guid owner, MailSelection input, CancellationToken ct)
    {
        if (services.GetService(typeof(AccountStore)) is not AccountStore store) return MailAccess.NotConnected;
        var account = await store.GetAsync(owner, input.Account, ct);
        if (account is null) return MailAccess.AccountNotFound;
        var folder = input.Folder.Trim();
        var ids = input.Distinct();
        var role = (await tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), ct, owner, account.Id, folder)).FirstOrDefault();
        if (role is null)
        {
            try
            {
                await using var server = await MailAccess.OpenAsync(services, owner, account.Id, ct);
                if (server is null) return MailAccess.NotConnected;
                if (!(await server.RolesAsync(ct)).TryGetValue(folder, out role)) return MailAccess.NoSuchFolder;
            }
            catch (MailServerException) { return ServerFailed; }
        }
        if (ids.Contains("")) return NoIdentity;
        return new Prepared(services, owner, account, folder, role, ids);
    }

    /// <summary>Where "archive" puts a mail: all mail on Gmail, else the archive folder. Null: the mailbox has none.</summary>
    public static Task<string?> ArchiveFolderAsync(IMailServer server, CancellationToken ct) => FolderOfRoleAsync(server, server.IsGmail ? "all" : "archive", ct);

    /// <summary>The folder with this role on the server now (All Mail is in no copy of Mail's), or null.</summary>
    public static async Task<string?> FolderOfRoleAsync(IMailServer server, string role, CancellationToken ct) =>
        (await server.RolesAsync(ct)).Where(x => x.Value == role).Select(x => x.Key).Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The target of a move by hand or by the AI: a folder of this account in the cache with an ordinary role; never the folder the mails are in.</summary>
    public static async Task<Result<(string Folder, string Role)>> TargetAsync(SqlTx tx, Guid owner, Prepared from, string target, CancellationToken ct)
    {
        target = target.Trim();
        var role = (await tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), ct, owner, from.Account.Id, target)).FirstOrDefault();
        if (role is null || !TargetRoles.Contains(role)) return MailAccess.NoSuchFolder;
        if (target == from.Folder) return Error.Invalid("organize.same_folder", "The mails are in this folder already.");
        return (target, role);
    }

    /// <summary>
    /// Moves the mails of a call from <paramref name="from"/> into <paramref name="to"/>, moves them in the cache (their heads in the target are asked right away; the next sync writes the same rows) and remembers the Undo of what this step moved, with the labels it had.
    /// Mails that are in the target already count as done (a first try whose answer was lost keeps its Undo); mails in neither folder are counted as gone. When none is there at all the answer is <see cref="MovedOn"/>.
    /// </summary>
    public static async ValueTask<Result<Organized>> MoveAsync(IServiceProvider services, SqlTx tx, Prepared p, string from, string to, string toRole, TimeProvider clock, CancellationToken ct)
    {
        var db = services.GetRequiredService<DataSources>().Write;
        var route = new Route(db, p.Owner, p.Account.Id, from, to, from == p.Folder && p.Role == "all") { Questions = toRole == "trash" ? services.GetRequiredService<Questions>() : null };
        using var held = await HoldAsync(services, p.Owner, p.Account.Id, p.Ids, [from, to], ct);
        Moving? moving = null;
        var failed = await OnServerAsync(p, async s => moving = await MoveMailsAsync(s, route, p.Ids, static _ => ListStep, ct, partly: true), ct);
        if (failed is not null) return failed;
        var done = moving!;
        if (done.MoreThanSaid) return MoreThanSaid;
        // the Undo first, at once and on its own: from here on the mails are moved, whatever becomes of this request (trash_mail runs without a question because it can be taken back)
        var ours = done.Ours;
        var id = Guid.Empty;
        if (ours.Count > 0)
        {
            id = Guid.NewGuid();
            await RememberAsync(db, clock, id, p, "move", from, to, null, [.. ours.Keys], [], ours, CancellationToken.None);
        }
        if (done.Gone.Count > 0) await db.ExecAsync(ForgetSql, ct, p.Owner, p.Account.Id, from, done.Gone.ToArray());          // on its own: an error below rolls the transaction back
        var there = done.There;
        if (there.Length == 0) return MovedOn;
        // on Gmail the trash and spam take every label off, so the mail leaves every folder of the copy; elsewhere it lies in one folder
        var strips = toRole is "trash" or "junk" && p.Account.Kind == AccountKind.Gmail;
        if (strips) await tx.ExecAsync(ForgetEverywhereSql, ct, p.Owner, p.Account.Id, there);
        else await tx.ExecAsync(ForgetSql, ct, p.Owner, p.Account.Id, from, there);
        if (ours.Count > 0) await ForgetTriesAsync(tx, route, [.. ours.Keys], ct);
        // the target shows them on the next page load, not only after the next sync: the mailbox says which numbers they got there. A fault or a stop here fails alone; the next sync writes the rows then
        try { if (await p.ServerAsync(ct) is { } now) await CacheBackAsync(now, tx, p.Owner, p.Account.Id, from, to, there, ct); }
        catch (Exception e) when (e is MailServerException or OperationCanceledException) { }
        var missing = p.Ids.Length - there.Length;
        return new Organized(id, there.Length + done.Further, done.Checked ? missing : done.Gone.Count, done.Already.Count, done.Checked ? 0 : missing - done.Gone.Count, strips && ours.Values.Any(l => l.Any(OwnLabel)));
    }

    /// <summary>Sets read or star on the server, then in the cache; remembers the values before as the Undo. Mails that are not in the folder any more are counted as gone.</summary>
    public static async ValueTask<Result<Organized>> FlagAsync(IServiceProvider services, SqlTx tx, Prepared p, string flag, bool value, TimeProvider clock, CancellationToken ct)
    {
        var seen = flag == "seen" ? value : (bool?)null;
        var starred = flag == "starred" ? value : (bool?)null;
        if (seen == false) services.GetService<Mail.Reading.ReadMarks>()?.Cancel(p.Account.Id, p.Ids);
        using var held = await HoldAsync(services, p.Owner, p.Account.Id, p.Ids, [p.Folder], ct);
        // of the copies of one mail the one that differs from the new value counts, so the Undo takes the step back
        var cached = (await tx.QueryAsync("select gmail_id, seen, starred from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and gmail_id = any($4)",
            static r => (Id: r.GetString(0), Seen: r.GetBoolean(1), Starred: r.GetBoolean(2)), ct, p.Owner, p.Account.Id, p.Folder, p.Ids))
            .GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Any(x => (flag == "seen" ? x.Seen : x.Starred) != value) ? !value : value, StringComparer.Ordinal);
        var further = 0;
        Dictionary<string, bool> before = new(StringComparer.Ordinal);
        var failed = await OnServerAsync(p, async s =>
        {
            var set = await SetFlagsByIdAsync(s, p.Folder, p.Ids, seen, starred, ct, async found =>
            {
                // the values the Undo puts back: from the copy, else from the server, before anything changes
                var unknown = found.Where(f => !cached.ContainsKey(f.Key)).SelectMany(f => f.Value.Select(uid => (Uid: uid, Id: f.Key))).ToDictionary(x => x.Uid, x => x.Id);
                if (unknown.Count > 0)
                    foreach (var h in await s.HeadersOfAsync(p.Folder, [.. unknown.Keys.Order()], ct))
                        if (!cached.TryGetValue(unknown[h.Uid], out var had) || had == value) cached[unknown[h.Uid]] = flag == "seen" ? h.Seen : h.Starred;
            });
            before = set.Keys.ToDictionary(k => k, k => cached.GetValueOrDefault(k), StringComparer.Ordinal);
            further = Copies(set, set.Keys);
        }, ct);
        if (failed is not null) return failed;
        string[] gone = [.. p.Ids.Where(i => !before.ContainsKey(i))];
        if (gone.Length > 0) await services.GetRequiredService<DataSources>().Write.ExecAsync(ForgetSql, ct, p.Owner, p.Account.Id, p.Folder, gone);
        if (before.Count == 0) return MovedOn;
        await SetInCacheAsync(tx, p.Owner, p.Account.Id, flag, value, [.. before.Keys], ct);
        var id = Guid.NewGuid();
        await RememberAsync(tx, clock, id, p, "flag", p.Folder, null, flag, [.. before.Keys], [.. before.Values], null, ct);
        return new Organized(id, before.Count + further, gone.Length);
    }

    /// <summary>Deletes the mails of the trash for good, on the server and then in the cache. No Undo. Mails that are not in the trash any more are counted as gone.</summary>
    public static async ValueTask<Result<DeletedMails>> DeleteAsync(IServiceProvider services, SqlTx tx, Prepared p, CancellationToken ct)
    {
        using var held = await HoldAsync(services, p.Owner, p.Account.Id, p.Ids, [p.Folder], ct);
        string[] there = [];
        var deleted = 0;
        var isTrash = true;
        var more = false;
        var failed = await OnServerAsync(p, async s =>
        {
            // the role is asked from the mailbox itself: what is deleted here is gone for good
            isTrash = (await s.RolesAsync(ct)).GetValueOrDefault(p.Folder) == "trash";
            if (!isTrash) return;
            var found = await s.FindAsync(p.Folder, p.Ids, ct);
            if (more = services.GetRequiredService<Questions>().MoreThanSaid(p.Owner, p.Account.Id, p.Folder, found)) return;
            var uids = Uids(found, found.Keys);
            if (uids.Length > 0) await s.DeleteAsync(p.Folder, uids, ct);
            (there, deleted) = ([.. found.Keys], uids.Length);
        }, ct);
        if (failed is not null) return failed;
        if (!isTrash) return NoTrash;
        if (more) return MoreThanSaid;
        string[] gone = [.. p.Ids.Except(there, StringComparer.Ordinal)];
        if (gone.Length > 0) await services.GetRequiredService<DataSources>().Write.ExecAsync(ForgetSql, ct, p.Owner, p.Account.Id, p.Folder, gone);
        if (there.Length == 0) return GoneFromTrash;
        await tx.ExecAsync(ForgetSql, ct, p.Owner, p.Account.Id, p.Folder, there);
        await tx.ExecAsync("delete from mail_text where owner_id = $1 and account_id = $2 and gmail_id = any($3)", ct, p.Owner, p.Account.Id, there);          // deleted for good: its kept text too
        return new DeletedMails(deleted, gone.Length);
    }

    /// <summary>Takes back what an action did (the id it answered): mails go back to their folder and get their labels back, flags their values. Only the caller's own record; it is used up by the first Undo that did everything it could.</summary>
    public static async ValueTask<Result<Undone>> UndoAsync(IServiceProvider services, SqlTx tx, Guid owner, Guid id, CancellationToken ct)
    {
        var rows = (await tx.QueryAsync("select account_id, kind, folder_id, target_id, flag, gmail_ids, before, labels::text from mail_undo where owner_id = $1 and id = $2",
            static r => new Step(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetFieldValue<string[]>(5), r.GetFieldValue<bool[]>(6), r.GetString(7)), ct, owner, id));
        if (rows.Count == 0) return UndoNone;
        var done = rows[0].Kind == "move" ? await UndoMoveAsync(services, tx, owner, rows[0], ct) : await UndoFlagAsync(services, tx, owner, rows[0], ct);
        if (done.Ok && !done.Value.Retry) await tx.ExecAsync("delete from mail_undo where owner_id = $1 and id = $2", ct, owner, id);
        return done;
    }

    /// <summary>Joins the records of steps of one kind on one folder of one account into one; answers the ids that are left.</summary>
    public static async Task<IReadOnlyList<Guid>> JoinUndoAsync(SqlTx tx, Guid owner, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var rows = await tx.QueryAsync("select id, account_id, kind, folder_id, target_id, flag, gmail_ids, before, labels::text from mail_undo where owner_id = $1 and id = any($2)",
            static r => (Id: r.GetGuid(0), Step: new Step(r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.GetFieldValue<string[]>(6), r.GetFieldValue<bool[]>(7), r.GetString(8))), ct, owner, ids.ToArray());
        var left = new List<Guid>();
        foreach (var same in rows.GroupBy(r => (r.Step.Account, r.Step.Kind, r.Step.Folder, r.Step.Target, r.Step.Flag)))
        {
            var parts = same.ToList();
            left.Add(parts[0].Id);
            if (parts.Count == 1) continue;
            var labels = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var part in parts)
                foreach (var (id, its) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(part.Step.Labels) ?? []) labels[id] = its;
            await tx.ExecAsync("update mail_undo set gmail_ids = $3, before = $4, labels = $5::text::jsonb where owner_id = $1 and id = $2", ct, owner, parts[0].Id,
                parts.SelectMany(p => p.Step.GmailIds).ToArray(), parts.SelectMany(p => p.Step.Before).ToArray(), System.Text.Json.JsonSerializer.Serialize(labels));
            await tx.ExecAsync("delete from mail_undo where owner_id = $1 and id = any($2)", ct, owner, parts.Skip(1).Select(p => p.Id).ToArray());
        }
        return left;
    }

    /// <summary>One row of <c>mail_undo</c>.</summary>
    private sealed record Step(Guid Account, string Kind, string Folder, string? Target, string? Flag, string[] GmailIds, bool[] Before, string Labels);

    // the mails are looked for in the target folder by their mail id, however old they are there; one that is back already (a first Undo whose answer was lost) counts as back
    private static async ValueTask<Result<Undone>> UndoMoveAsync(IServiceProvider services, SqlTx tx, Guid owner, Step u, CancellationToken ct)
    {
        var db = services.GetRequiredService<DataSources>().Write;
        var labels = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(u.Labels) ?? [];
        var total = u.GmailIds.Length;
        using var held = await HoldAsync(services, owner, u.Account, u.GmailIds, [u.Target!, u.Folder, Inbox], ct);
        var back = 0;
        var further = 0;
        var retry = false;
        var failed = await WithServerAsync(services, owner, u.Account, async s =>
        {
            var moved = await MoveOrFindAsync(db, owner, u.Account, s, u.Target!, u.Folder, u.GmailIds, ct);
            (back, further) = (moved.There.Length + moved.Further, moved.Further);
            var given = await GiveBackLabelsAsync(db, owner, u.Account, s, u.Folder, labels.Where(l => moved.There.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value), ct);
            retry = !moved.Checked || given is null;
            await CacheBackAsync(s, tx, owner, u.Account, u.Target!, u.Folder, moved.There, ct);
            if (given is not null && given.Contains("\\Inbox") && !IsInbox(u.Folder)) await CacheBackAsync(s, tx, owner, u.Account, Inbox, Inbox, moved.There, ct);
        }, ct);
        if (failed is not null) return failed;
        return back == 0 && !retry ? UndoGone : Outcome(back, total + further, retry);
    }

    private static async ValueTask<Result<Undone>> UndoFlagAsync(IServiceProvider services, SqlTx tx, Guid owner, Step u, CancellationToken ct)
    {
        var before = u.GmailIds.Select((id, i) => (Id: id, Value: u.Before[i])).ToDictionary(x => x.Id, x => x.Value, StringComparer.Ordinal);
        string[] done = [];
        var further = 0;
        if (u.Flag == "seen") services.GetService<Mail.Reading.ReadMarks>()?.Cancel(u.Account, u.GmailIds);
        using var held = await HoldAsync(services, owner, u.Account, u.GmailIds, [u.Folder], ct);
        var failed = await WithServerAsync(services, owner, u.Account, async s =>
        {
            var found = new List<string>();
            foreach (var value in new[] { true, false })
            {
                string[] group = [.. IdsOf(u.GmailIds).Where(id => before[id] == value)];
                if (group.Length == 0) continue;
                var set = await SetFlagsByIdAsync(s, u.Folder, group, u.Flag == "seen" ? value : null, u.Flag == "starred" ? value : null, ct);
                found.AddRange(set.Keys);
                further += Copies(set, set.Keys);
            }
            done = [.. found];
        }, ct);
        if (failed is not null) return failed;
        if (done.Length == 0) return UndoGone;
        foreach (var group in done.GroupBy(id => before[id]))
            await SetInCacheAsync(tx, owner, u.Account, u.Flag!, group.Key, [.. group], ct);
        return Outcome(done.Length + further, before.Count + further, false);
    }

    private static Undone Outcome(int back, int total, bool retry) => new(back, total, retry
        ? $"Taken back: {back} of {total} mails. The mailbox stopped answering before everything was put back: run the undo again."
        : back == total
            ? $"Taken back: {back} of {total} mails."
            : $"Only {back} of {total} mails could be taken back. The others could not be found any more.", retry);

    public static string[] IdsOf(IEnumerable<string> ids) => [.. ids.Where(i => i.Length > 0).Distinct(StringComparer.Ordinal)];

    private static async Task SetInCacheAsync(SqlTx tx, Guid owner, Guid account, string flag, bool value, string[] ids, CancellationToken ct) =>
        await tx.ExecAsync(flag == "seen" ? SeenSql : StarredSql, ct, owner, account, ids, value);

    private static async Task RememberAsync(NpgsqlDataSource db, TimeProvider clock, Guid id, Prepared p, string kind, string folder, string? target, string? flag, string[] ids, bool[] before, IReadOnlyDictionary<string, string[]>? labels, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await db.ExecAsync(OldUndoSql, ct, p.Owner, now.AddDays(-1));
        await db.ExecAsync(UndoSql, ct, id, p.Owner, p.Account.Id, kind, folder, target, flag, ids, before, System.Text.Json.JsonSerializer.Serialize(labels ?? new Dictionary<string, string[]>()), now);
    }

    private const string OldUndoSql = "delete from mail_undo where owner_id = $1 and created < $2";          // an Undo is for the moment after the action
    private const string UndoSql = "insert into mail_undo (id, owner_id, account_id, kind, folder_id, target_id, flag, gmail_ids, before, labels, created) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10::text::jsonb, $11)";

    private static async Task RememberAsync(SqlTx tx, TimeProvider clock, Guid id, Prepared p, string kind, string folder, string? target, string? flag, string[] ids, bool[] before, IReadOnlyDictionary<string, string[]>? labels, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await tx.ExecAsync(OldUndoSql, ct, p.Owner, now.AddDays(-1));
        await tx.ExecAsync(UndoSql, ct, id, p.Owner, p.Account.Id, kind, folder, target, flag, ids, before, System.Text.Json.JsonSerializer.Serialize(labels ?? new Dictionary<string, string[]>()), now);
    }

    /// <summary>Runs work on the call's mailbox; a fault of the server is <see cref="ServerFailed"/> (its words never leave), no mailbox is <c>mail.not_connected</c>. Null: it worked.</summary>
    private static async ValueTask<Error?> OnServerAsync(Prepared p, Func<IMailServer, Task> work, CancellationToken ct)
    {
        try
        {
            if (await p.ServerAsync(ct) is not { } server) return MailAccess.NotConnected;
            await work(server);
            return null;
        }
        catch (MailServerException) { return ServerFailed; }
    }

    /// <summary>The same for an Undo, which names only the account.</summary>
    private static async ValueTask<Error?> WithServerAsync(IServiceProvider services, Guid owner, Guid account, Func<IMailServer, Task> work, CancellationToken ct)
    {
        try
        {
            var server = await MailAccess.OpenAsync(services, owner, account, ct);
            if (server is null) return MailAccess.NotConnected;
            await using (server) await work(server);
            return null;
        }
        catch (MailServerException) { return ServerFailed; }
    }
}
