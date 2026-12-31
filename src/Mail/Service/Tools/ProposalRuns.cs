using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Logic;
using Mail.Organize;
using Mail.Outbox;
using Mail.Sync;

namespace Mail.Tools;

// Slice C: the three runs. The send is Danger.Dangerous with NoUndo (DECISIONS 3): base's tool door never frees it and never covers it with a chat's yes; it runs only with the hub's statement that the person
// approved exactly this id and this hash. The draft and the move are Routine since DECISIONS 35 (a draft deletes nothing; a move goes back with undo_move_proposal; the trash is never a target here). Every
// run still waits for the person's press at JulOS unless he freed the tool. The service checks again by itself: the proposal is the caller's, is open, and its payload still has the hash the card showed.
// Nothing here sets seen or starred (DECISIONS 8).

/// <param name="Id">The id a propose tool returned.</param>
/// <param name="Hash">The hash the same propose tool returned.</param>
public sealed record ProposalRun(Guid Id, string Hash)
{
    public Error? Check()
    {
        var v = new Validator();
        if (Id == Guid.Empty) v.Fail("id", Validator.Required);
        v.Text("hash", Hash, 100);
        return v.Error;
    }
}

/// <summary>What <c>send_proposal</c> answers: the mail is <c>queued</c>, not sent. It leaves from the outbox a few seconds later; when it cannot, the person is told.</summary>
public sealed record QueuedMail(string State);

/// <summary>Sends the mail of a proposal made with <c>propose_send</c>: it goes into the person's outbox, like "Senden" (DECISIONS 38), in the same transaction that marks the proposal done, so it is never sent twice.</summary>
[Tool(Main = true)]
public sealed class SendProposal(TimeProvider clock) : Service<ProposalRun, QueuedMail>
{
    // GoesOut true: the mail leaves to addresses the AI chose, so only the person's yes to exactly these values sends it
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewSendProposal), NoUndo = true, GoesOut = true, ForeignText = true };

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<QueuedMail>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MailPayload>(await ProposalStore.LockAsync(c.Tx, c.UserId, c.In.Id, c.Ct), ProposalStore.Send, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var account = proposal.Value.AccountId;
        if ((await c.Tx.QueryAsync("select 1 from mail_account where owner_id = $1 and id = $2", static r => r.GetInt32(0), c.Ct, c.UserId, account)).Count == 0) return MailAccess.NotConnected;
        if (!await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
        await OutboxStore.AddAsync(c.Tx, c.UserId, account, proposal.Value.ToOutgoing(), clock.GetUtcNow().Add(OutboxWorker.Delay), c.Ct);
        c.Changed("send", "proposal", c.In.Id.ToString("D"), null, null);
        return new QueuedMail("queued");
    }
}

/// <summary>Saves the mail of a proposal made with <c>propose_draft</c> as a draft in the mailbox.</summary>
[Tool(Main = true)]
public sealed class DraftProposal(IServiceProvider services) : Service<ProposalRun, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Preview = typeof(PreviewDraftProposal), GoesOut = false };

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<None>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MailPayload>(await ProposalStore.LockAsync(c.Tx, c.UserId, c.In.Id, c.Ct), ProposalStore.Draft, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var server = await MailAccess.OpenAsync(services, c.UserId, proposal.Value.AccountId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            if (!await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
            await server.SaveDraftAsync(proposal.Value.ToOutgoing(), c.Ct);
        }
        c.Changed("draft", "proposal", c.In.Id.ToString("D"), null, null);
        return new None();
    }
}

/// <summary>What one run of <c>move_proposal</c> did.</summary>
/// <param name="Moved">How many mails this run moved.</param>
/// <param name="Already">How many were in the target folder already (a first try whose answer was lost): nothing was moved twice.</param>
/// <param name="Failed">How many were not moved because the mailbox failed after others were: the proposal stays open and a second run moves only these.</param>
public sealed record MoveDone(int Moved, int Already, int Failed)
{
    /// <summary>The same in words.</summary>
    public string Result => (Already == 0 ? $"Moved: {Moved}." : $"Moved: {Moved}. {Already} were in the target folder already, nothing was moved twice.")
        + (Failed == 0 ? "" : $" {Failed} failed and stay where they are: run move_proposal again for them. undo_move_proposal takes the moved ones back.");
}

/// <summary>
/// Moves the group of mails of a proposal made with <c>propose_move</c>: exactly the listed mails, each from its own folder, into the target, each named by its Gmail id (<see cref="Organizer"/>), wherever its number is now.
/// Before anything moves, every mail must be in its folder or in the target already, and the target must exist; otherwise nothing is moved and the proposal stays open. A mail without a known Gmail id is never moved.
/// A mail that was in the target before this proposal ran is answered as already there and is not part of the undo, unless an earlier try of this proposal moved it (its answer was lost).
/// When a later folder fails after mails were moved, the answer says how many moved and how many failed: the moved ones are written down (with their undo), the proposal stays open and the next run moves only the rest.
/// </summary>
[Tool(Main = true)]
public sealed class MoveProposal(IServiceProvider services, DataSources data, SyncRound round, Questions questions) : Service<ProposalRun, MoveDone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Preview = typeof(PreviewMoveProposal), Undo = typeof(UndoMoveProposal), GoesOut = false, ForeignText = true };

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<MoveDone>> Run(Call<ProposalRun> c)
    {
        var stored = await ProposalStore.LockAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        var proposal = ProposalStore.Verify<MovePayload>(stored, ProposalStore.Move, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var move = proposal.Value;
        // the level may have changed since the proposal was made: re-checked at run time; nothing moves and the proposal stays open
        var account = services.GetService(typeof(AccountStore)) is AccountStore store ? await store.GetAsync(c.UserId, move.AccountId, c.Ct) : null;
        if (account is null) return MailAccess.NotConnected;
        if (account.Cleanup == Cleanup.Off) return MailAccess.CleanupOff;

        var done = new List<MovedItem>(ProposalStore.ReadMoved(stored!)?.Undo ?? []);          // what an earlier, half done run moved
        var pending = move.Mails.Where(m => !done.Any(d => d.Folder == m.Folder && d.GmailId == m.GmailId)).ToList();
        var moved = 0;
        var already = 0;
        try
        {
            var server = await MailAccess.OpenAsync(services, c.UserId, move.AccountId, c.Ct);
            if (server is null) return MailAccess.NotConnected;
            await using (server)
            {
                var roles = await server.RolesAsync(c.Ct);
                if (!roles.TryGetValue(move.Target, out var targetRole)) return Error.NotFound("proposal.folder_gone", "The target folder does not exist.");
                if (targetRole == "trash") return MailAccess.UseTrashMail;           // danger is fixed per tool: a move into the trash is trash_mail, which is dangerous
                if (pending.Any(m => m.GmailId.Length == 0)) return Organizer.NoIdentity;

                // every folder is looked at before anything moves
                foreach (var folder in pending.GroupBy(m => m.Folder, StringComparer.Ordinal))
                {
                    var here = await server.FindAsync(folder.Key, [.. folder.Select(m => m.GmailId)], c.Ct);
                    if (questions.MoreThanSaid(c.UserId, move.AccountId, folder.Key, here)) return Organizer.MoreThanSaid;
                    string[] missing = [.. folder.Where(m => !here.ContainsKey(m.GmailId)).Select(m => m.GmailId)];
                    if (missing.Length > 0 && (await server.FindAsync(move.Target, missing, c.Ct)).Count < missing.Length) return MailGone;
                }
                using var held = await Organizer.HoldAsync(round, data.Write, c.UserId, move.AccountId, [.. pending.Select(m => m.GmailId)], [move.Target, .. pending.Select(m => m.Folder)], c.Ct);
                foreach (var folder in pending.GroupBy(m => m.Folder, StringComparer.Ordinal))
                {
                    var route = new Organizer.Route(data.Write, c.UserId, move.AccountId, folder.Key, move.Target, roles.GetValueOrDefault(folder.Key) == "all");
                    var step = await Organizer.MoveMailsAsync(server, route, [.. folder.Select(m => m.GmailId)], _ => c.In.Id, c.Ct);
                    var ours = step.Ours;
                    done.AddRange(folder.Where(m => ours.ContainsKey(m.GmailId)).Select(m => new MovedItem(m.Folder, m.Uid, m.GmailId, ours[m.GmailId])));
                    moved += step.Moved.Count;
                    already += step.Earlier.Count + step.Already.Count;
                    if (step.There.Length > 0) await c.Tx.ExecAsync(Organizer.ForgetSql, c.Ct, c.UserId, move.AccountId, folder.Key, step.There);
                    if (ours.Count > 0) await Organizer.ForgetTriesAsync(c.Tx, route, [.. ours.Keys], c.Ct);
                }
            }
        }
        catch (MailServerException)
        {
            if (moved + already == 0) return Organizer.ServerFailed;          // nothing happened: the proposal stays as it was
        }

        var failed = pending.Count - moved - already;
        if (failed > 0 && moved + already == 0) return MailGone;          // every mail left its folder between the look and the move
        if (failed == 0 && !await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
        await ProposalStore.RememberMovedAsync(c.Tx, c.UserId, c.In.Id, done, c.Ct);          // for undo_move_proposal
        c.Changed("move", "proposal", c.In.Id.ToString("D"), null, null);
        return new MoveDone(moved, already, failed);
    }

    private static Error MailGone => Error.Conflict("proposal.mail_gone", "A mail of the group is not in its folder any more.");
}

/// <summary>
/// The undo of <c>move_proposal</c>: takes the mails that were moved out of the target folder, puts each back into the folder it came from and gives it the labels it had. It works from the proposal's id alone: the run wrote down the Gmail id of each mail, and it is found
/// in the target however old it is there (<see cref="Organizer"/>). A mail that is not there any more (moved on, deleted) is left alone; one that is back already counts as back. When none is found the answer is <c>proposal.undo_gone</c>.
/// When something fails, the answer says how many are back and how many failed, and the failed ones (and what could not be checked) stay to be taken back by a second run; afterwards the proposal remembers nothing to undo.
/// Only the caller's own move proposal counts, else "not found" (DATA-03).
/// </summary>
[Tool]
public sealed class UndoMoveProposal(IServiceProvider services, DataSources data, SyncRound round) : Service<Guid, Undone>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<Undone>> Run(Call<Guid> c)
    {
        var stored = await ProposalStore.LockAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (stored is null || stored.Kind != ProposalStore.Move || ProposalStore.ReadMoved(stored) is not { Undo.Count: > 0 } moved)
            return Error.NotFound("proposal.nothing_to_undo", "No move of this proposal can be taken back.");
        var left = moved.Undo!.ToList();
        var total = left.Count;
        int back = 0, already = 0, lost = 0;
        var failed = false;
        try
        {
            var server = await MailAccess.OpenAsync(services, c.UserId, moved.AccountId, c.Ct);
            if (server is null) return MailAccess.NotConnected;
            await using (server)
            {
                using var held = await Organizer.HoldAsync(round, data.Write, c.UserId, moved.AccountId, [.. moved.Undo!.Select(m => m.GmailId)], [moved.Target, Organizer.Inbox, .. moved.Undo!.Select(m => m.Folder)], c.Ct);
                foreach (var folder in moved.Undo!.GroupBy(m => m.Folder, StringComparer.Ordinal))
                {
                    var step = await Organizer.MoveOrFindAsync(data.Write, c.UserId, moved.AccountId, server, moved.Target, folder.Key, [.. folder.Select(m => m.GmailId)], c.Ct);
                    var there = folder.Where(m => step.There.Contains(m.GmailId)).ToList();
                    back += there.Count;
                    already += there.Count(m => !step.Moved.Contains(m.GmailId));
                    var labels = there.DistinctBy(m => m.GmailId).ToDictionary(m => m.GmailId, m => m.Labels?.ToArray() ?? [], StringComparer.Ordinal);
                    var given = await Organizer.GiveBackLabelsAsync(data.Write, c.UserId, moved.AccountId, server, folder.Key, labels, c.Ct);
                    if (given is null) failed = true;          // back, but without its labels: a second run gives them
                    else
                    {
                        left.RemoveAll(there.Contains);
                        if (step.Checked)
                        {
                            lost += folder.Count() - there.Count;
                            left.RemoveAll(m => m.Folder == folder.Key);          // what is in neither folder cannot be taken back, now or later
                        }
                    }
                    failed |= !step.Checked;
                    await Organizer.CacheBackAsync(server, c.Tx, c.UserId, moved.AccountId, moved.Target, folder.Key, step.There, c.Ct);
                    if (given is not null && given.Contains("\\Inbox") && !Organizer.IsInbox(folder.Key))
                        await Organizer.CacheBackAsync(server, c.Tx, c.UserId, moved.AccountId, Organizer.Inbox, Organizer.Inbox, step.There, c.Ct);
                }
            }
        }
        catch (MailServerException)
        {
            if (back == 0) return Organizer.ServerFailed;
            failed = true;
        }
        if (back == 0) return failed ? Organizer.ServerFailed : Error.Conflict("proposal.undo_gone", "The mails are not in the target folder any more.");
        await ProposalStore.RememberMovedAsync(c.Tx, c.UserId, c.In, left, c.Ct);
        c.Changed("undo", "proposal", c.In.ToString("D"), null, null);
        var text = $"Taken back: {back} of {total} mails.";
        if (already > 0) text += $" {already} of them were back already, nothing was moved twice.";
        if (lost > 0) text += $" {lost} could not be found any more.";
        if (failed) text += $" {left.Count} failed: run the undo again for them.";
        return new Undone(back, total, text, failed);
    }
}
