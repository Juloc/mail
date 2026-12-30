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
public sealed record UnsubscribePreview(string Action, string Sender, string Way, string Target, string? From, string? Subject, string? Text);

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewUnsubscribe(Unsubscriber unsubscriber) : Service<SenderInput, UnsubscribePreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write");

    protected override Error? Validate(SenderInput input) => input.Check();

    protected override async ValueTask<Result<UnsubscribePreview>> Run(Call<SenderInput> c)
    {
        var offer = await unsubscriber.OfferAsync(c.UserId, c.In.Address, c.Ct);
        if (!offer.Ok) return offer.Error!;
        var w = offer.Value.Ways;
        return w.OneClick ? new UnsubscribePreview("Unsubscribe with one request to the sender's server. It cannot be taken back.", c.In.Address, Unsubscribed.OneClick, w.Link!.AbsoluteUri, null, null, null)
            : w.Mail is { } m ? new UnsubscribePreview("Send this mail to unsubscribe. It cannot be taken back.", c.In.Address, Unsubscribed.Mail, m.To, offer.Value.From, m.Subject, m.Text)
            : new UnsubscribePreview("Only a link is offered; nothing is sent. The person opens it.", c.In.Address, Unsubscribed.Link, w.Link!.AbsoluteUri, null, null, null);
    }
}

/// <summary>
/// "Abbestellen" for one sender: one click (RFC 8058) where the newest mail offers it, else a mail to its <c>mailto:</c> address through the outbox, else the https link is answered for the person to open. What Mail did itself is kept.
/// </summary>
[Tool]
public sealed class UnsubscribeSender(Unsubscriber unsubscriber, UnsubscribePost post, TimeProvider clock) : Service<SenderInput, UnsubscribeResult>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, NoUndo = true, Preview = typeof(PreviewUnsubscribe), GoesOut = true, ForeignText = true };

    protected override Error? Validate(SenderInput input) => input.Check();

    protected override async ValueTask<Result<UnsubscribeResult>> Run(Call<SenderInput> c)
    {
        var offer = await unsubscriber.OfferAsync(c.UserId, c.In.Address, c.Ct);
        if (!offer.Ok) return offer.Error!;
        var w = offer.Value.Ways;
        var now = clock.GetUtcNow();
        string how;
        if (w.OneClick && await post.SendAsync(w.Link!, c.Ct)) how = Unsubscribed.OneClick;
        else if (w.Mail is { } m)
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
