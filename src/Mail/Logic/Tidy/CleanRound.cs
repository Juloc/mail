using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// The moves of a run of Aufräumen and taking it back (DECISIONS 65). The list of mails is fixed when the run is made; here it is worked off in batches of <see cref="Batch"/>. Right before each batch every guard is read again
/// (<see cref="GroupSql"/>) and the mailbox is asked which of the mails are starred now. A mail is moved by its lasting id through <see cref="Organizer"/>, never deleted, and written down with where it came from and its labels;
/// a run that was cut off goes on with what still waits, and a move whose answer was lost is found again (<c>mail_move_try</c>). Logs hold numbers and codes only.
/// </summary>
public sealed class CleanRound(NpgsqlDataSource db, IMailServerFactory factory, SyncRound round, LookSteps steps, TimeProvider clock, ILogger<CleanRound> log)
{
    public const int Batch = 100;

    /// <summary>How long a run and what it moved are kept, and so how long it can be taken back.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private sealed record Item(string GmailId, string Group);

    /// <summary>The open mailboxes of one run, and what was learned about where to move to.</summary>
    private sealed class Boxes : IAsyncDisposable
    {
        public Dictionary<Guid, IMailServer?> Servers { get; } = [];
        public Dictionary<(Guid, string, string), (string? Folder, string Reason)> Targets { get; } = [];

        public async ValueTask DisposeAsync()
        {
            foreach (var server in Servers.Values) if (server is not null) await server.DisposeAsync();
        }
    }

    /// <summary>Runs older than <see cref="Keep"/> go with their mails.</summary>
    public Task PurgeAsync(Guid owner, CancellationToken ct) =>
        db.ExecAsync("delete from mail_clean_run where owner_id = $1 and created < $2 and state <> 'running' and undo is distinct from 'running'", ct, owner, clock.GetUtcNow() - Keep);

    /// <summary>Moves what still waits. False: stopped before the end (<paramref name="goOn"/>). A server that cannot be reached is thrown, so the run is tried again.</summary>
    public async Task<bool> MoveAsync(Guid owner, Guid run, Func<Task<bool>> goOn, CancellationToken ct)
    {
        await using var boxes = new Boxes();
        while (true)
        {
            if (!await goOn()) return false;
            var next = (await db.QueryAsync("select account_id, target, folder from mail_clean_item where owner_id = $1 and run_id = $2 and state = 'waiting' order by account_id, target, folder limit 1",
                static r => (Account: r.GetGuid(0), Target: r.GetString(1), Folder: r.GetString(2)), ct, owner, run));
            if (next.Count == 0) return true;
            var (account, target, folder) = next[0];
            var items = await db.QueryAsync("select gmail_id, grp from mail_clean_item where owner_id = $1 and run_id = $2 and state = 'waiting' and account_id = $3 and target = $4 and folder = $5 order by grp, gmail_id limit $6",
                static r => new Item(r.GetString(0), r.GetString(1)), ct, owner, run, account, target, folder, Batch);
            if (!boxes.Servers.TryGetValue(account, out var server)) boxes.Servers[account] = server = await factory.OpenAsync(owner, account, ct);
            if (server is null) { await FailAsync(owner, run, account, target, folder, "mail.not_connected", ct); continue; }
            if (!boxes.Targets.TryGetValue((account, target, folder), out var where)) boxes.Targets[(account, target, folder)] = where = await TargetAsync(server, target, folder, ct);
            if (where.Folder is null) { await FailAsync(owner, run, account, target, folder, where.Reason, ct); continue; }
            try { await BatchAsync(owner, run, account, server, where.Folder, target, items, ct); }
            catch (MailServerException e) when (e.Code == "mail.imap_command")
            {
                // the server refuses this step: asking again gets the same answer, so these are said not to have moved and the run goes on
                log.LogWarning("A batch of Aufräumen was refused: {Cause}.", SyncFailure.Cause(e));
                await MarkAsync(owner, run, account, items.Select(i => i.GmailId), ItemState.Failed, "mail.server_failed", ct);
            }
        }
    }

    /// <summary>The folder on the server a target means; the folder of a "folder" target is made when it is not there.</summary>
    private async Task<(string? Folder, string Reason)> TargetAsync(IMailServer server, string target, string name, CancellationToken ct)
    {
        if (target != TargetKind.Folder)
        {
            var found = target == TargetKind.Trash ? await Organizer.FolderOfRoleAsync(server, "trash", ct) : await Organizer.ArchiveFolderAsync(server, ct);
            return (found, found is not null ? "" : target == TargetKind.Trash ? "organize.no_trash" : "organize.no_archive");
        }
        var named = (await server.FoldersAsync(ct)).FirstOrDefault(f => f.Role == "label" && (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Id, name, StringComparison.OrdinalIgnoreCase)));
        if (named is not null) return (named.Id, "");
        try { return ((await server.CreateFolderAsync(name, ct)).Id, ""); }
        catch (MailServerException e)
        {
            log.LogWarning("The folder of a group could not be made: {Cause}.", SyncFailure.Cause(e));
            return (null, "tidy.no_folder");
        }
    }

    private async Task BatchAsync(Guid owner, Guid run, Guid account, IMailServer server, string to, string target, IReadOnlyList<Item> items, CancellationToken ct)
    {
        string[] ids = [.. items.Select(i => i.GmailId)];
        var inbox = (await db.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), ct, owner, account));
        using var held = await Organizer.HoldAsync(round, db, owner, account, ids, [.. inbox, to], ct);

        // the guards once more, as the copy knows the mails now: a mail of a group must still be in it, a mail of a sender's rule must still be free to move
        var allowed = await db.QueryAsync(GroupSql.With + """
            select i.gmail_id, i.grp, i.inbox_folder, i.other_folder from item i where i.account_id = $3 and i.gmail_id = any($4) and i.grp is not null
            union all
            select f.gmail_id, '', f.inbox_folder, f.other_folder from free f where f.account_id = $3 and f.gmail_id = any($4)
              and f.gmail_id not in (select n.gmail_id from mail_sort_no n where n.owner_id = $1 and n.account_id = $3)
              and f.sender not in (select n.sender from mail_sort_no n where n.owner_id = $1 and n.sender <> '')
            """, static r => (Id: r.GetString(0), Group: r.GetString(1), Inbox: r.IsDBNull(2) ? null : r.GetString(2), Other: r.IsDBNull(3) ? null : r.GetString(3)),
            ct, owner, GroupSql.AnyAge(clock), account, ids);
        var from = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var item in items)
        {
            var now = allowed.FirstOrDefault(a => a.Id == item.GmailId && a.Group == item.Group);
            var source = now.Id is null ? null : now.Inbox ?? (target == TargetKind.Trash ? now.Other : null);
            if (source is null) { kept.Add(item.GmailId); continue; }
            if (!from.TryGetValue(source, out var list)) from[source] = list = [];
            list.Add(item.GmailId);
        }
        await MarkAsync(owner, run, account, kept, ItemState.Kept, "", ct);

        foreach (var (source, wanted) in from)
        {
            // a star set a moment ago is at the server before it is in the copy
            var found = await server.FindAsync(source, wanted, ct);
            var starred = (await server.MarksAsync(source, ct)).Starred.ToHashSet();
            var stars = found.Where(f => f.Value.Any(starred.Contains)).Select(f => f.Key).ToList();
            await MarkAsync(owner, run, account, stars, ItemState.Kept, "", ct);
            string[] move = [.. wanted.Except(stars, StringComparer.Ordinal)];
            if (move.Length == 0) continue;
            var route = new Organizer.Route(db, owner, account, source, to);
            // partly: when the server refuses some of them and moves the others, those that went are written down, so the Undo brings them back
            var done = await Organizer.MoveMailsAsync(server, route, move, _ => run, ct, partly: true);
            await WriteAsync(owner, run, account, server, route, target, done, ct);
            if (done.Checked) continue;
            var still = (await server.FindAsync(source, move, ct)).Keys.Where(id => !done.Moved.ContainsKey(id)).ToArray();
            await MarkAsync(owner, run, account, still, ItemState.Failed, "mail.server_failed", ct);
        }
    }

    // what was moved is written down and leaves the copy in one write
    private async Task WriteAsync(Guid owner, Guid run, Guid account, IMailServer server, Organizer.Route route, string target, Organizer.Moving done, CancellationToken ct)
    {
        var ours = done.Ours;
        await using var tx = await SqlTx.BeginAsync(db, ct);
        foreach (var (id, labels) in ours)
            await tx.ExecAsync("update mail_clean_item set state = 'moved', from_folder = $5, to_folder = $6, labels = $7 where owner_id = $1 and run_id = $2 and account_id = $3 and gmail_id = $4",
                ct, owner, run, account, id, route.From, route.To, labels);
        string[] elsewhere = [.. done.Already, .. done.Gone];
        if (elsewhere.Length > 0)
            await tx.ExecAsync("update mail_clean_item set state = 'gone' where owner_id = $1 and run_id = $2 and account_id = $3 and gmail_id = any($4)", ct, owner, run, account, elsewhere);
        string[] left = [.. ours.Keys, .. elsewhere];
        if (target == TargetKind.Trash && ours.Count > 0) await tx.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and gmail_id = any($3)", ct, owner, account, ours.Keys.ToArray());
        if (left.Length > 0) await tx.ExecAsync(Organizer.ForgetSql, ct, owner, account, route.From, left);
        if (ours.Count > 0)
        {
            await Organizer.ForgetTriesAsync(tx, route, [.. ours.Keys], ct);
            await Organizer.CacheBackAsync(server, tx, owner, account, route.From, route.To, [.. ours.Keys], ct);
        }
        await tx.CommitAsync(ct);
    }

    private Task MarkAsync(Guid owner, Guid run, Guid account, IEnumerable<string> ids, string state, string reason, CancellationToken ct)
    {
        string[] these = [.. ids];
        return these.Length == 0 ? Task.CompletedTask
            : db.ExecAsync("update mail_clean_item set state = $5, reason = $6 where owner_id = $1 and run_id = $2 and account_id = $3 and gmail_id = any($4) and state = 'waiting'", ct, owner, run, account, these, state, reason);
    }

    private Task FailAsync(Guid owner, Guid run, Guid account, string target, string folder, string reason, CancellationToken ct) =>
        db.ExecAsync("update mail_clean_item set state = 'failed', reason = $6 where owner_id = $1 and run_id = $2 and account_id = $3 and target = $4 and folder = $5 and state = 'waiting'", ct, owner, run, account, target, folder, reason);

    /// <summary>
    /// Takes back what a run moved: every mail goes to the folder it came from and gets its labels again. A mail that cannot be found any more is "lost". Goes on where it was when it was cut off; false:
    /// <paramref name="goOn"/> said to stop for now.
    /// </summary>
    public async Task<bool> UndoAsync(Guid owner, Guid run, Func<Task<bool>> goOn, CancellationToken ct)
    {
        await using var boxes = new Boxes();
        while (true)
        {
            if (!await goOn()) return false;
            var next = await db.QueryAsync("select account_id, from_folder, to_folder from mail_clean_item where owner_id = $1 and run_id = $2 and state = 'moved' order by account_id, from_folder, to_folder limit 1",
                static r => (Account: r.GetGuid(0), From: r.GetString(1), To: r.GetString(2)), ct, owner, run);
            if (next.Count == 0)
            {
                // a mail that came back is a new row of the copy: without its pattern and mailing-list mark it would be in no group until the next look-through
                while (await steps.ReadBatchAsync(owner, ct))
                    if (!await goOn()) return false;
                await steps.MarkAsync(owner, goOn, ct);
                return true;
            }
            var (account, from, to) = next[0];
            var items = await db.QueryAsync("select gmail_id, labels from mail_clean_item where owner_id = $1 and run_id = $2 and state = 'moved' and account_id = $3 and from_folder = $4 and to_folder = $5 order by gmail_id limit $6",
                static r => (Id: r.GetString(0), Labels: r.GetFieldValue<string[]>(1)), ct, owner, run, account, from, to, Batch);
            string[] ids = [.. items.Select(i => i.Id)];
            if (!boxes.Servers.TryGetValue(account, out var server)) boxes.Servers[account] = server = await factory.OpenAsync(owner, account, ct);
            // a mailbox that cannot be opened loses nothing: the run of the queue tries again, and after that the person can
            if (server is null) throw new MailServerException("mail.not_connected", "No mailbox connected.");
            var there = new HashSet<string>(StringComparer.Ordinal);
            {
                try
                {
                    using var held = await Organizer.HoldAsync(round, db, owner, account, ids, [from, to, Organizer.Inbox], ct);
                    var moved = await Organizer.MoveOrFindAsync(db, owner, account, server, to, from, ids, ct);
                    there.UnionWith(moved.There);
                    // a mail that could not be looked for, or labels that could not be put back: the run of the queue tries again, nothing is written down yet
                    if (!moved.Checked) throw new MailServerException("mail.unreachable", "The mail server could not be reached.");
                    var labels = items.Where(i => there.Contains(i.Id)).ToDictionary(i => i.Id, i => i.Labels, StringComparer.Ordinal);
                    var given = await Organizer.GiveBackLabelsAsync(db, owner, account, server, from, labels, ct) ?? throw new MailServerException("mail.unreachable", "The mail server could not be reached.");
                    await using var tx = await SqlTx.BeginAsync(db, ct);
                    await Organizer.CacheBackAsync(server, tx, owner, account, to, from, moved.There, ct);
                    if (given.Contains("\\Inbox") && !Organizer.IsInbox(from)) await Organizer.CacheBackAsync(server, tx, owner, account, Organizer.Inbox, Organizer.Inbox, moved.There, ct);
                    await tx.CommitAsync(ct);
                }
                catch (MailServerException e) when (e.Code == "mail.imap_command") { log.LogWarning("Taking back a batch was refused: {Cause}.", SyncFailure.Cause(e)); }
            }
            await db.ExecAsync("update mail_clean_item set state = case when gmail_id = any($5) then 'restored' else 'lost' end where owner_id = $1 and run_id = $2 and account_id = $3 and gmail_id = any($4)",
                ct, owner, run, account, ids, there.ToArray());
        }
    }
}
