using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Logic;
using Npgsql;

namespace Mail.Tidy;

/// <summary>The ways out of the list of the newest mail of a sender, and the account that mail is in.</summary>
public sealed record UnsubscribeOffer(Guid Account, string From, UnsubscribeWays Ways);

/// <summary>
/// What one unsubscribe would do, all of it: the account, the sender, the way, the exact target and, for a mail, the address it leaves from, its subject and its text. <see cref="Mark"/> is its fingerprint (as the AI's proposals are fingerprinted):
/// the press carries the one of the question, and only the same may run.
/// </summary>
public sealed record UnsubscribeQuestion(Guid Account, string Sender, string Way, string Target, string? From, string? Subject, string? Text)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Mark => ProposalStore.HashOf(ProposalStore.Canonical(this));

    /// <summary>The question for one way, or for the first the offer has (one click, else mail, else link) when none is named. Null when the offer does not have the named way.</summary>
    public static UnsubscribeQuestion? Of(UnsubscribeOffer offer, string sender, string? way)
    {
        var w = offer.Ways;
        return (way ?? (w.OneClick ? Unsubscribed.OneClick : w.Mail is not null ? Unsubscribed.Mail : Unsubscribed.Link)) switch
        {
            Unsubscribed.OneClick when w.OneClick => new(offer.Account, sender, Unsubscribed.OneClick, w.Link!.AbsoluteUri, null, null, null),
            Unsubscribed.Mail when w.Mail is { } m => new(offer.Account, sender, Unsubscribed.Mail, m.To, offer.From, m.Subject, m.Text),
            Unsubscribed.Link when w.Link is { } link => new(offer.Account, sender, Unsubscribed.Link, link.AbsoluteUri, null, null, null),
            _ => null,
        };
    }
}

/// <summary>Reads what the newest mail of a sender says about leaving its list. Not from spam: answering there only tells the sender the address lives.</summary>
public sealed class Unsubscriber(NpgsqlDataSource db, IMailServerFactory factory)
{
    public static Error Unknown => Error.NotFound("tidy.sender_not_found", "There is no mail of this sender.");
    public static Error NoWay => Error.Conflict("tidy.no_unsubscribe", "The sender's newest mail offers no safe way to unsubscribe.");

    public static Error Refused => Error.Conflict("tidy.unsubscribe_refused", "The sender's server did not accept the request. Nothing else was tried. A mail or the link is a question of its own.");
    public static Error Changed => Error.Conflict("tidy.unsubscribe_changed", "What unsubscribing would do is not what was shown. Nothing was sent. Ask again.");

    public async Task<Result<UnsubscribeOffer>> OfferAsync(Guid owner, string sender, CancellationToken ct)
    {
        var mail = await db.QueryAsync("""
            select h.account_id, h.folder_id, h.gmail_id, a.address from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id
            join mail_account a on a.owner_id = h.owner_id and a.id = h.account_id
            where h.owner_id = $1 and h.sender = $2 and h.gmail_id <> '' and s.role not in ('sent', 'drafts', 'junk')
            order by coalesce(h.arrived, h.date) desc limit 1
            """, static r => (Account: r.GetGuid(0), Folder: r.GetString(1), Id: r.GetString(2), From: r.GetString(3)), ct, owner, sender);
        if (mail.Count == 0) return Unknown;
        try
        {
            await using var server = await factory.OpenAsync(owner, mail[0].Account, ct);
            if (server is null) return Error.NotFound("mail.not_connected", "No mailbox connected yet.");
            if (!(await server.FindAsync(mail[0].Folder, [mail[0].Id], ct)).TryGetValue(mail[0].Id, out var uids)) return Error.Conflict("mail.not_found", "This mail does not exist any more.");
            var head = await server.ListHeadersAsync(mail[0].Folder, uids[0], ct);
            var ways = UnsubscribeHeader.Read(head.Unsubscribe, head.Post, head.Authentication, sender);
            return ways.Any ? new UnsubscribeOffer(mail[0].Account, mail[0].From, ways) : NoWay;
        }
        catch (MailServerException) { return Organize.Organizer.ServerFailed; }
    }
}
