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

/// <summary>
/// What unsubscribing from a sender would do: the way, the exact target, for a mail its subject and text, and <c>shown</c>. <c>unsubscribe_sender</c> takes <c>way</c> and <c>shown</c> from here and refuses when they no longer match.
/// Without a way: one click where the newest mail offers it, else a mail, else the link; the way "mail" or "link" can be asked for.
/// </summary>
[Tool]
public sealed class ReadUnsubscribe(Unsubscriber unsubscriber) : Service<UnsubscribeInput, UnsubscribePreview>
{
    // GoesOut false: it reads the person's own mailbox; the sender it names is only searched by
    public override ServiceInfo Info => new(Op.Read, "mail.write") { ForeignText = true, GoesOut = false };

    protected override Error? Validate(UnsubscribeInput input) => input.Check();

    protected override ValueTask<Result<UnsubscribePreview>> Run(Call<UnsubscribeInput> c) => UnsubscribePreview.OfAsync(unsubscriber, c.UserId, c.In, c.Ct);
}

/// <summary>The card of the approval: only for a call that names what was shown, so no yes is asked for a call that would be refused.</summary>
[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewUnsubscribe(Unsubscriber unsubscriber) : Service<UnsubscribeInput, UnsubscribePreview>
{
    public override ServiceInfo Info => new(Op.Read, "mail.write") { ForeignText = true };

    protected override Error? Validate(UnsubscribeInput input) => input.CheckPress();

    protected override ValueTask<Result<UnsubscribePreview>> Run(Call<UnsubscribeInput> c) => UnsubscribePreview.OfAsync(unsubscriber, c.UserId, c.In, c.Ct);
}

/// <summary>
/// "Abbestellen" for one sender, by the way the question showed and no other: one click (RFC 8058), a mail to its <c>mailto:</c> address through the outbox, or the https link answered for the person to open. What Mail did itself is kept.
/// </summary>
[Tool]
public sealed class UnsubscribeSender(Unsubscriber unsubscriber, UnsubscribePost post, TimeProvider clock) : Service<UnsubscribeInput, UnsubscribeResult>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, NoUndo = true, Preview = typeof(PreviewUnsubscribe), GoesOut = true, ForeignText = true };

    protected override Error? Validate(UnsubscribeInput input) => input.CheckPress();

    protected override async ValueTask<Result<UnsubscribeResult>> Run(Call<UnsubscribeInput> c)
    {
        var offer = await unsubscriber.OfferAsync(c.UserId, c.In.Address, c.Ct);
        if (!offer.Ok) return offer.Error!;
        // nothing runs but what the question showed: a newer mail may name another target or text
        if (UnsubscribeQuestion.Of(offer.Value, c.In.Address, c.In.Way) is not { } q || q.Mark != c.In.Shown) return Unsubscriber.Changed;
        var now = clock.GetUtcNow();
        // only the way that was shown: a request that fails is not followed by a mail, that is another question
        if (q.Way == Unsubscribed.Link) return new UnsubscribeResult(Unsubscribed.Link, q.Target, null);
        if (q.Way == Unsubscribed.OneClick)
        {
            if (!await post.SendAsync(offer.Value.Ways.Link!, c.Ct)) return Unsubscriber.Refused;
        }
        else await OutboxStore.AddAsync(c.Tx, c.UserId, q.Account, new OutgoingMail([q.Target], [], [], q.Subject!, q.Text!, null, []), now + OutboxWorker.Delay, c.Ct);
        var how = q.Way;
        await c.Tx.ExecAsync("insert into mail_unsubscribe (owner_id, sender, how, at) values ($1, $2, $3, $4) on conflict (owner_id, sender) do update set how = excluded.how, at = excluded.at",
            c.Ct, c.UserId, c.In.Address, how, now);
        return new UnsubscribeResult(how, null, now);
    }
}
