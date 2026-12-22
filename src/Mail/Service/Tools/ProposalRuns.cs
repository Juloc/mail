using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Logic;
using Mail.Outbox;

namespace Mail.Tools;

// Slice C: the three runs. Each is Danger.Dangerous (DECISIONS 3): base's tool door never frees one and never covers one with a chat's yes; it runs only with the hub's statement that the person
// approved exactly this id and this hash. Besides that, the service checks again by itself: the proposal is the caller's, is open, and its payload still has the hash the card showed.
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
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewSendProposal), NoUndo = true };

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
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewDraftProposal) };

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
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewMoveProposal) };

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
            if (!(await server.FoldersAsync(c.Ct)).Any(f => f.Id == move.Target)) return Error.NotFound("proposal.folder_gone", "The target folder does not exist.");
            foreach (var m in move.Mails)
                if (await MailAccess.FindSameAsync(server, m.Folder, m.Uid, m.GmailId, c.Ct) is null) return Error.Conflict("proposal.mail_gone", "A mail of the group is not in its folder any more.");
            if (!await ProposalStore.MarkDoneAsync(c.Tx, c.UserId, c.In.Id, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
            foreach (var folder in move.Mails.GroupBy(m => m.Folder, StringComparer.Ordinal))
                await server.MoveAsync(folder.Key, [.. folder.Select(m => m.Uid)], move.Target, c.Ct);
        }
        c.Changed("move", "proposal", c.In.Id.ToString("D"), null, null);
        return new None();
    }
}
