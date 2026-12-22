using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Logic;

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

/// <summary>Sends the mail of a proposal made with <c>propose_send</c>.</summary>
[Tool(Main = true)]
public sealed class SendProposal(IServiceProvider services) : Service<ProposalRun, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewSendProposal), NoUndo = true };

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<None>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MailPayload>(await ProposalStore.LockAsync(c.Tx, c.UserId, c.In.Id, c.Ct), ProposalStore.Send, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var server = await MailAccess.OpenAsync(services, c.UserId, proposal.Value.AccountId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            // marked first: a failure of the server throws or returns an error, and the transaction then rolls the mark back, so the proposal stays open
            if (!await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
            await server.SendAsync(proposal.Value.ToOutgoing(), c.Ct);
        }
        c.Changed("send", "proposal", c.In.Id.ToString("D"), null, null);
        return new None();
    }
}

/// <summary>Saves the mail of a proposal made with <c>propose_draft</c> as a draft in the mailbox.</summary>
[Tool(Main = true)]
public sealed class DraftProposal(IServiceProvider services) : Service<ProposalRun, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Preview = typeof(PreviewDraftProposal) };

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

/// <summary>
/// Moves the group of mails of a proposal made with <c>propose_move</c>: exactly the listed mails, each from its own folder, into the target. Before anything moves, every mail must still be in its folder (the same mail, by its Gmail id)
/// and the target must exist; otherwise nothing is moved and the proposal stays open.
/// </summary>
[Tool(Main = true)]
public sealed class MoveProposal(IServiceProvider services) : Service<ProposalRun, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Preview = typeof(PreviewMoveProposal), Undo = typeof(UndoMoveProposal) };

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<None>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MovePayload>(await ProposalStore.LockAsync(c.Tx, c.UserId, c.In.Id, c.Ct), ProposalStore.Move, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var move = proposal.Value;
        // the level may have changed since the proposal was made: re-checked at run time; nothing moves and the proposal stays open
        var account = services.GetService(typeof(AccountStore)) is AccountStore store ? await store.GetAsync(c.UserId, move.AccountId, c.Ct) : null;
        if (account is null) return MailAccess.NotConnected;
        if (account.Cleanup == Cleanup.Off) return MailAccess.CleanupOff;
        var server = await MailAccess.OpenAsync(services, c.UserId, move.AccountId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var target = (await server.FoldersAsync(c.Ct)).FirstOrDefault(f => f.Id == move.Target);
            if (target is null) return Error.NotFound("proposal.folder_gone", "The target folder does not exist.");
            if (target.Role == "trash") return MailAccess.UseTrashMail;           // danger is fixed per tool: a move into the trash is trash_mail, which is dangerous
            var moved = new List<MovedItem>();
            foreach (var m in move.Mails)
            {
                var found = await MailAccess.FindSameAsync(server, m.Folder, m.Uid, m.GmailId, c.Ct);
                if (found is null) return Error.Conflict("proposal.mail_gone", "A mail of the group is not in its folder any more.");
                moved.Add(new MovedItem(m.Folder, m.Uid, found.GmailId));
            }
            if (!await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
            foreach (var folder in move.Mails.GroupBy(m => m.Folder, StringComparer.Ordinal))
                await server.MoveAsync(folder.Key, [.. folder.Select(m => m.Uid)], move.Target, c.Ct);
            await ProposalStore.RememberMovedAsync(c.Tx, c.UserId, c.In.Id, moved, c.Ct);          // for undo_move_proposal
        }
        c.Changed("move", "proposal", c.In.Id.ToString("D"), null, null);
        return new None();
    }
}

/// <summary>
/// The undo of <c>move_proposal</c>: takes the mails that run moved out of the target folder and puts each back into the folder it came from. It works from the proposal's id alone: the run wrote down the Gmail id of each mail (a mail has a new UID in the target),
/// and the mails are looked for among the newest 200 of the target. A mail that is not there any more (moved on, deleted) is left alone; when none is there the answer is <c>proposal.undo_gone</c>. It runs once: afterwards the proposal remembers nothing to undo.
/// Only the caller's own done move proposal counts, else "not found" (DATA-03).
/// </summary>
[Tool]
public sealed class UndoMoveProposal(IServiceProvider services) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var stored = await ProposalStore.LockAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (stored is null || stored.Kind != ProposalStore.Move || stored.State != "done" || ProposalStore.ReadMoved(stored) is not { Undo.Count: > 0 } moved)
            return Error.NotFound("proposal.nothing_to_undo", "No move of this proposal can be taken back.");
        var server = await MailAccess.OpenAsync(services, c.UserId, moved.AccountId, c.Ct);
        if (server is null) return MailAccess.NotConnected;
        var back = 0;
        await using (server)
        {
            var inTarget = await server.HeadersBeforeAsync(moved.Target, uint.MaxValue, 200, c.Ct);
            foreach (var folder in moved.Undo!.GroupBy(m => m.Folder, StringComparer.Ordinal))
            {
                var uids = inTarget.Where(h => h.GmailId.Length > 0 && folder.Any(m => m.GmailId == h.GmailId)).Select(h => h.Uid).ToList();
                if (uids.Count == 0) continue;
                await server.MoveAsync(moved.Target, uids, folder.Key, c.Ct);
                back += uids.Count;
            }
        }
        if (back == 0) return Error.Conflict("proposal.undo_gone", "The mails are not in the target folder any more.");
        await ProposalStore.ForgetMovedAsync(c.Tx, c.UserId, c.In, c.Ct);
        c.Changed("undo", "proposal", c.In.ToString("D"), null, null);
        return new None();
    }
}
