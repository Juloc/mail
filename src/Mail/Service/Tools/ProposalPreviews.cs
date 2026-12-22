using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Logic;

namespace Mail.Tools;

// Slice C: what the person sees before one press (DECISIONS 3, 9): the whole mail with its recipients, or every mail of the group with the target. The tool door runs the preview, as the person,
// when it refuses a run for lack of an approval, and a client shows it on its card. A preview is a read of the person's own proposal; it refuses the same way a run does (not theirs, not open, changed).
// The limits of a proposal (NewMail, NewMove) keep every answer under 8000 characters.

/// <summary>The whole mail of a send or draft proposal, as it would leave: <paramref name="From"/> is the address of the account it goes through.</summary>
public sealed record MailPreview(string Action, string From, IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Text, string? InReplyTo);

/// <summary>One mail of a group to move: where it is, who sent it and what it is about. <paramref name="Found"/> is false when the mail is not in that folder any more (the run would then refuse).</summary>
public sealed record MovePreviewMail(string Folder, uint Uid, string From, string Subject, bool Found);

/// <summary>Every mail of the group and the folder they go to.</summary>
public sealed record MovePreview(string Action, string Account, string Target, string TargetName, IReadOnlyList<MovePreviewMail> Mails);

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewSendProposal(IServiceProvider services) : Service<ProposalRun, MailPreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<MailPreview>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MailPayload>(await ProposalStore.FindAsync(c.Sql, c.UserId, c.In.Id, c.Ct), ProposalStore.Send, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var m = proposal.Value;
        return new MailPreview("Send this mail now, as it is shown, to all its recipients. It cannot be taken back.", await MailAccess.AddressOfAsync(services, c.UserId, m.AccountId, c.Ct), m.To, m.Cc, m.Bcc, m.Subject, m.Text, m.InReplyTo);
    }
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewDraftProposal(IServiceProvider services) : Service<ProposalRun, MailPreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<MailPreview>> Run(Call<ProposalRun> c)
    {
        var proposal = ProposalStore.Verify<MailPayload>(await ProposalStore.FindAsync(c.Sql, c.UserId, c.In.Id, c.Ct), ProposalStore.Draft, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var m = proposal.Value;
        return new MailPreview("Save this mail as a draft in the mailbox. Nothing is sent.", await MailAccess.AddressOfAsync(services, c.UserId, m.AccountId, c.Ct), m.To, m.Cc, m.Bcc, m.Subject, m.Text, m.InReplyTo);
    }
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewMoveProposal(IServiceProvider services) : Service<ProposalRun, MovePreview>
{
    private const int FromLength = 28, SubjectLength = 36;

    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(ProposalRun input) => input.Check();

    protected override async ValueTask<Result<MovePreview>> Run(Call<ProposalRun> c)
    {
        var stored = await ProposalStore.FindAsync(c.Sql, c.UserId, c.In.Id, c.Ct);
        var proposal = ProposalStore.Verify<MovePayload>(stored, ProposalStore.Move, c.In.Hash);
        if (!proposal.Ok) return proposal.Error!;
        var move = proposal.Value;
        // after a half done run the card names what is still to move
        var done = ProposalStore.ReadMoved(stored!)?.Undo ?? [];
        var pending = move.Mails.Where(m => !done.Any(d => d.Folder == m.Folder && d.Uid == m.Uid)).ToList();
        return await MailAccess.LiveAsync(ct => Preview(c, move, pending, ct), c.Ct);
    }

    private async ValueTask<Result<MovePreview>> Preview(Call<ProposalRun> c, MovePayload move, IReadOnlyList<MoveItem> pending, CancellationToken ct)
    {
        var server = await MailAccess.OpenAsync(services, c.UserId, move.AccountId, ct);
        if (server is null) return MailAccess.NotConnected;
        await using (server)
        {
            var name = (await server.FoldersAsync(ct)).FirstOrDefault(f => f.Id == move.Target)?.Name ?? move.Target;
            // each mail is looked up by its Gmail id, as the run does: another mail under the same number is never shown as the one meant
            var now = new Dictionary<(string, string), uint>();
            foreach (var folder in move.Mails.GroupBy(m => m.Folder, StringComparer.Ordinal))
                foreach (var found in await server.FindAsync(folder.Key, [.. folder.Select(m => m.GmailId).Where(i => i.Length > 0)], ct))
                    now[(folder.Key, found.Key)] = found.Value;
            var mails = new List<MovePreviewMail>();
            foreach (var m in pending)
            {
                var h = now.TryGetValue((m.Folder, m.GmailId), out var uid) ? await MailAccess.FindAsync(server, m.Folder, uid, ct) : null;
                mails.Add(h is null ? new MovePreviewMail(m.Folder, m.Uid, "", "", false) : new MovePreviewMail(m.Folder, m.Uid, Cut(h.From, FromLength), Cut(h.Subject, SubjectLength), true));
            }
            return new MovePreview($"Move exactly these {mails.Count} mails into the target folder. Nothing else is moved.", await MailAccess.AddressOfAsync(services, c.UserId, move.AccountId, ct), move.Target, Cut(name, NewMove.MaxFolder), mails);
        }
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
