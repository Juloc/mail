using System.Text.RegularExpressions;
using Base.Core;
using Base.Service;
using Mail.Logic;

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
public sealed partial record NewMail(IReadOnlyList<string> To, string Subject, string Text, IReadOnlyList<string>? Cc = null, IReadOnlyList<string>? Bcc = null, string? InReplyTo = null)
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
public sealed class ProposeSend : Service<NewMail, Proposal>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(NewMail input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMail> c)
    {
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, ProposalStore.Send, c.In.Check().Payload!, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);          // the kind and the id only; no mail text goes into the AI's history (DECISIONS 5)
        return new Proposal(made.Id, made.Hash);
    }
}

/// <summary>Stores a mail as a proposal to save as a draft. Nothing is saved: that is <c>draft_proposal</c>, after the person's approval.</summary>
[Tool(Main = true)]
public sealed class ProposeDraft : Service<NewMail, Proposal>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(NewMail input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMail> c)
    {
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, ProposalStore.Draft, c.In.Check().Payload!, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);
        return new Proposal(made.Id, made.Hash);
    }
}

/// <param name="Folder">The folder id of the mail.</param>
/// <param name="Uid">The UID of the mail in that folder.</param>
public sealed record MailRef(string Folder, uint Uid);

/// <summary>A group of mails and the folder they should go into (DECISIONS 9).</summary>
/// <param name="Mails">The mails to move, at most 50.</param>
/// <param name="Target">The id of the target folder.</param>
public sealed record NewMove(IReadOnlyList<MailRef> Mails, string Target)
{
    public const int MaxMails = 50, MaxFolder = 200;

    /// <summary>Every wrong field at once, or the payload to store: the mails once each, in a fixed order, so one group always has one hash.</summary>
    public (MovePayload? Payload, Error? Error) Check()
    {
        var v = new Validator();
        var target = v.Text("target", Target, MaxFolder);
        var mails = new HashSet<(string Folder, uint Uid)>();
        if (Mails is null || Mails.Count == 0) v.Fail("mails", Validator.Required);
        else if (Mails.Count > MaxMails) v.Fail("mails", Validator.TooLong);
        else
            foreach (var m in Mails)
            {
                var folder = (m?.Folder ?? "").Trim();
                if (m is null || m.Uid == 0 || folder.Length is 0 or > MaxFolder || folder.Any(char.IsControl) || folder == target) v.Fail("mails", Validator.NotValid);
                else mails.Add((folder, m.Uid));
            }
        return v.Ok ? (new MovePayload(target, [.. mails.OrderBy(m => m.Folder, StringComparer.Ordinal).ThenBy(m => m.Uid).Select(m => new MoveItem(m.Folder, m.Uid))]), null) : (null, v.Error);
    }
}

/// <summary>Stores a group of mails and a target folder as a proposal to move. Nothing is moved: that is <c>move_proposal</c>, after the person's approval.</summary>
[Tool(Main = true)]
public sealed class ProposeMove : Service<NewMove, Proposal>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(NewMove input) => input.Check().Error;

    protected override async ValueTask<Result<Proposal>> Run(Call<NewMove> c)
    {
        var made = await ProposalStore.AddAsync(c.Tx, c.UserId, ProposalStore.Move, c.In.Check().Payload!, c.Ct);
        c.Changed("create", "proposal", made.Id.ToString("D"), null, null);
        return new Proposal(made.Id, made.Hash);
    }
}
