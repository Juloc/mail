using System.Text.RegularExpressions;
using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Logic;
using Mail.Organize;

namespace Mail.Tools;

// Slice C: the AI's proposals (DECISIONS 3, 4, 9). A proposal is only a row in Mail: nothing reaches the mailbox until the person approved the run of exactly this id and hash.
// The limits are chosen so that a card can always show the whole proposal in under 8000 characters (the previews).

/// <summary>What a propose tool answers: the id of the proposal and its hash. The run tool takes both back; the person approves exactly these values.</summary>
public sealed record Proposal(Guid Id, string Hash);

/// <summary>A mail for a model to propose: <c>propose_send</c> and <c>propose_draft</c> take the same fields.</summary>
/// <param name="To">The recipients' addresses, at least one.</param>
/// <param name="Cc">Copy recipients; none when left out.</param>
/// <param name="Bcc">Blind copy recipients; none when left out.</param>
/// <param name="InReplyTo">The Message-ID of the mail this answers; none for a new mail.</param>
/// <param name="Account">The sending account's address or id. Needed when the person has several accounts, unless this is a reply with <paramref name="ReplyTo"/> (then the account that received that mail sends).</param>
/// <param name="ReplyTo">Folder and UID of the mail this answers, as read_mail gave them; with several accounts it decides the sender.</param>
public sealed partial record NewMail(IReadOnlyList<string> To, string Subject, string Text, IReadOnlyList<string>? Cc = null, IReadOnlyList<string>? Bcc = null, string? InReplyTo = null, string? Account = null, MailRef? ReplyTo = null)
{
    public const int MaxRecipients = 20, MaxAddress = 100, MaxSubject = 200, MaxText = 4000;

    [GeneratedRegex(@"^[^\s@<>,;:""()\[\]\\]+@[^\s@<>,;:""()\[\]\\]+\.[^\s@<>,;:""()\[\]\\]+$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Address();

    /// <summary>Every wrong field at once, or the payload to store (addresses trimmed, texts trimmed).</summary>
    public (MailPayload? Payload, Error? Error) Check()
    {
        var v = new Validator();
        var to = Addresses(v, "to", To, 1);
        var cc = Addresses(v, "cc", Cc, 0);
        var bcc = Addresses(v, "bcc", Bcc, 0);
        if (to.Count + cc.Count + bcc.Count > MaxRecipients) v.Fail("to", Validator.TooLong);
        var subject = v.OptionalText("subject", Subject, MaxSubject);
        var text = v.Text("text", Text, MaxText, multiline: true);
        var reply = v.OptionalText("inReplyTo", InReplyTo, MaxSubject);
        v.OptionalText("account", Account, MaxSubject);
        return v.Ok ? (new MailPayload(to, cc, bcc, subject, text, reply.Length == 0 ? null : reply), null) : (null, v.Error);
    }

    private static List<string> Addresses(Validator v, string field, IReadOnlyList<string>? list, int min)
    {
        var clean = new List<string>();
        foreach (var raw in list ?? [])
        {
            var a = (raw ?? "").Trim();
            if (a.Length > MaxAddress || !Address().IsMatch(a)) v.Fail(field, Validator.NotValid);
            else clean.Add(a);
        }
        if (clean.Count < min) v.Fail(field, Validator.Required);
        return clean;
    }
}

/// <summary>Stores a mail as a proposal to send. Nothing is sent: that is <c>send_proposal</c>, after the person's approval.</summary>
[Tool(Main = true)]
public sealed class ProposeSend(IServiceProvider services) : Service<NewMail, Proposal>
{
    // GoesOut false: it takes addresses, but only stores a proposal in Mail's database; nothing is opened, sent or shown to anyone else (sending is send_proposal)
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(DropProposal), GoesOut = false };

    protected override Error? Validate(NewMail input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMail> c)
    {
        var sender = await MailAccess.SenderAsync(services, c.Tx, c.UserId, c.In.Account, c.In.ReplyTo, c.Ct);
        if (!sender.Ok) return sender.Error!;
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, sender.Value.Id, ProposalStore.Send, c.In.Check().Payload! with { AccountId = sender.Value.Id }, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);          // the kind and the id only; no mail text goes into the AI's history (DECISIONS 5)
        return new Proposal(made.Id, made.Hash);
    }
}

/// <summary>Stores a mail as a proposal to save as a draft. Nothing is saved: that is <c>draft_proposal</c>, after the person's approval.</summary>
[Tool(Main = true)]
public sealed class ProposeDraft(IServiceProvider services) : Service<NewMail, Proposal>
{
    // GoesOut false: as propose_send, a row in Mail's database and nothing else
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(DropProposal), GoesOut = false };

    protected override Error? Validate(NewMail input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMail> c)
    {
        var sender = await MailAccess.SenderAsync(services, c.Tx, c.UserId, c.In.Account, c.In.ReplyTo, c.Ct);
        if (!sender.Ok) return sender.Error!;
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, sender.Value.Id, ProposalStore.Draft, c.In.Check().Payload! with { AccountId = sender.Value.Id }, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);
        return new Proposal(made.Id, made.Hash);
    }
}

/// <param name="Folder">The folder id of the mail.</param>
/// <param name="Uid">The UID of the mail in that folder.</param>
public sealed record MailRef(string Folder, uint Uid);

/// <summary>A mail of a group to move, named by its lasting id.</summary>
/// <param name="Folder">The folder id the mail is in, as list_mail or search_mail gave it.</param>
/// <param name="Id">The id of the mail, as list_mail, search_mail, read_mail, read_thread or digest gave it.</param>
public sealed record MailKey(string Folder, string Id);

/// <summary>A group of mails and the folder they should go into (DECISIONS 9).</summary>
/// <param name="Mails">The mails to move, at most 40.</param>
/// <param name="Target">The id of the target folder.</param>
/// <param name="Account">The account's address or id the mails are in. Needed when the person has several accounts.</param>
public sealed record NewMove(IReadOnlyList<MailKey> Mails, string Target, string? Account = null)
{
    public const int MaxMails = 40, MaxFolder = 60;

    /// <summary>Every wrong field at once, or the payload to store: the mails once each, in a fixed order, so one group always has one hash.</summary>
    public (MovePayload? Payload, Error? Error) Check()
    {
        var v = new Validator();
        var target = v.Text("target", Target, MaxFolder);
        v.OptionalText("account", Account, 200);
        var mails = new HashSet<(string Folder, string Id)>();
        if (Mails is null || Mails.Count == 0) v.Fail("mails", Validator.Required);
        else if (Mails.Count > MaxMails) v.Fail("mails", Validator.TooLong);
        else
            foreach (var m in Mails)
            {
                var folder = (m?.Folder ?? "").Trim();
                if (m?.Id is not { Length: <= MailSelection.MaxId } id || id.Any(char.IsControl) || folder.Length is 0 or > MaxFolder || folder.Any(char.IsControl) || folder == target) v.Fail("mails", Validator.NotValid);
                else mails.Add((folder, id));
            }
        return v.Ok ? (new MovePayload(target, [.. mails.OrderBy(m => m.Folder, StringComparer.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal).Select(m => new MoveItem(m.Folder, 0, m.Id))]), null) : (null, v.Error);
    }
}

/// <summary>Stores a group of mails and a target folder as a proposal to move. Nothing is moved: that is <c>move_proposal</c>, after the person's approval.</summary>
[Tool(Main = true)]
public sealed class ProposeMove(IServiceProvider services) : Service<NewMove, Proposal>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Undo = typeof(DropProposal), GoesOut = false };

    protected override Error? Validate(NewMove input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMove> c)
    {
        var sender = await MailAccess.SenderAsync(services, c.Tx, c.UserId, c.In.Account, answered: null, c.Ct);
        if (!sender.Ok) return sender.Error!;
        if (sender.Value.Cleanup == Cleanup.Off) return MailAccess.CleanupOff;
        // the AI never invents labels: the target is a folder of this account in the sync cache (DATA-01: owner and account); the source is refused by Check()
        var known = await c.Tx.QueryAsync("select role from mail_sync where owner_id = $1 and account_id = $2 and folder_id = $3", static r => r.GetString(0), c.Ct, c.UserId, sender.Value.Id, c.In.Check().Payload!.Target);
        if (known.Count == 0) return MailAccess.NoSuchFolder;
        if (known[0] == "trash") return MailAccess.UseTrashMail;
        if (c.In.Check().Payload!.Mails.Any(m => m.GmailId.Length == 0)) return Organizer.NoIdentity;
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, sender.Value.Id, ProposalStore.Move, c.In.Check().Payload! with { AccountId = sender.Value.Id }, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);
        return new Proposal(made.Id, made.Hash);
    }
}

/// <summary>
/// Removes one of the caller's own OPEN proposals (the AI changed its mind, or the person said no). Nothing leaves Mail and nothing in the mailbox changes: the proposal just cannot be run any more.
/// The undo of the three propose tools. Another person's proposal is "not found"; one that was run or dropped already is a conflict, so the undo never touches what was done (DATA-03).
/// </summary>
[Tool]
public sealed class DropProposal : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var stored = await ProposalStore.LockAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (stored is null) return Error.NotFound("proposal.not_found", "No such proposal.");
        if (!await ProposalStore.DropAsync(c.Tx, c.UserId, c.In, c.Ct)) return Error.Conflict("proposal.not_open", "This proposal was already run or dropped.");
        c.Changed("drop", "proposal", c.In.ToString("D"), null, null);
        return new None();
    }
}
