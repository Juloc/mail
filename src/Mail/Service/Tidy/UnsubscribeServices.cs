using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Integrations;
using Mail.Outbox;

namespace Mail.Tidy;

// Unsubscribing (DECISIONS 65): always the person's press. The address and the mail come from a stranger's mail, so they are read narrowly (UnsubscribeHeader) and reached only through base's Outbound.

/// <summary>
/// What one press would do, for the question of the page and the card of the approval: how (<paramref name="Way"/>), the exact <paramref name="Target"/> (the whole address of the request or the link, or the recipient of the mail) and, for a mail,
/// the account it leaves from and its subject and text in full.
/// </summary>
public sealed record UnsubscribePreview(string Action, string Sender, string Way, string Target, string? From, string? Subject, string? Text, string Shown)
{
    internal static async ValueTask<Result<UnsubscribePreview>> OfAsync(Unsubscriber unsubscriber, Guid owner, UnsubscribeInput input, CancellationToken ct)
    {
        var offer = await unsubscriber.OfferAsync(owner, input.Address, ct);
        if (!offer.Ok) return offer.Error!;
        if (UnsubscribeQuestion.Of(offer.Value, input.Address, input.Way) is not { } q || (input.Shown is { } shown && shown != q.Mark)) return Unsubscriber.Changed;
        var action = q.Way switch
        {
            Unsubscribed.OneClick => "Unsubscribe with one request to the server at this address. It cannot be taken back.",
            Unsubscribed.Mail => "Send this mail to unsubscribe. It cannot be taken back.",
            _ => "Only a link is offered; nothing is sent. The person opens it.",
        };
        return new UnsubscribePreview(action, q.Sender, q.Way, q.Target, q.From, q.Subject, q.Text, q.Mark);
    }
}

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewUnsubscribe(Unsubscriber unsubscriber) : Service<UnsubscribeInput, UnsubscribePreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(UnsubscribeInput input) => input.Check();

    protected override ValueTask<Result<UnsubscribePreview>> Run(Call<UnsubscribeInput> c) => UnsubscribePreview.OfAsync(unsubscriber, c.UserId, c.In, c.Ct);
}

/// <summary>
/// "Abbestellen" for one sender: one click (RFC 8058) where the newest mail offers it, else a mail to its <c>mailto:</c> address through the outbox, else the https link is answered for the person to open. What Mail did itself is kept.
/// </summary>
[Tool]
public sealed class UnsubscribeSender(Unsubscriber unsubscriber, UnsubscribePost post, TimeProvider clock) : Service<UnsubscribeInput, UnsubscribeResult>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, NoUndo = true, Preview = typeof(PreviewUnsubscribe), GoesOut = true, ForeignText = true };

    protected override Error? Validate(UnsubscribeInput input) =>
        input.Check() ?? (input.Way is null || input.Shown is null ? Unsubscriber.Changed : null);

    protected override async ValueTask<Result<UnsubscribeResult>> Run(Call<UnsubscribeInput> c)
    {
        var offer = await unsubscriber.OfferAsync(c.UserId, c.In.Address, c.Ct);
        if (!offer.Ok) return offer.Error!;
        // nothing runs but what the question showed: a newer mail may name another target or text
        if (UnsubscribeQuestion.Of(offer.Value, c.In.Address, c.In.Way) is not { } q || q.Mark != c.In.Shown) return Unsubscriber.Changed;
        var w = offer.Value.Ways;
        var now = clock.GetUtcNow();
        string how;
        if (q.Way == Unsubscribed.OneClick && await post.SendAsync(w.Link!, c.Ct)) how = Unsubscribed.OneClick;
        else if (q.Way != Unsubscribed.Link && w.Mail is { } m)
        {
            await OutboxStore.AddAsync(c.Tx, c.UserId, offer.Value.Account, new OutgoingMail([m.To], [], [], m.Subject, m.Text, null, []), now + OutboxWorker.Delay, c.Ct);
            how = Unsubscribed.Mail;
        }
        else if (w.Link is { } link) return new UnsubscribeResult(Unsubscribed.Link, link.AbsoluteUri, null);
        else return Unsubscriber.NoWay;
        await c.Tx.ExecAsync("insert into mail_unsubscribe (owner_id, sender, how, at) values ($1, $2, $3, $4) on conflict (owner_id, sender) do update set how = excluded.how, at = excluded.at",
            c.Ct, c.UserId, c.In.Address, how, now);
        return new UnsubscribeResult(how, null, now);
    }
}
