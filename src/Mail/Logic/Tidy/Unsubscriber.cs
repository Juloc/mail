using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Tidy;

/// <summary>The ways out of the list of the newest mail of a sender, and the account that mail is in.</summary>
public sealed record UnsubscribeOffer(Guid Account, string From, UnsubscribeWays Ways);

/// <summary>Reads what the newest mail of a sender says about leaving its list. Not from spam: answering there only tells the sender the address lives.</summary>
public sealed class Unsubscriber(NpgsqlDataSource db, IMailServerFactory factory)
{
    public static Error Unknown => Error.NotFound("tidy.sender_not_found", "There is no mail of this sender.");
    public static Error NoWay => Error.Conflict("tidy.no_unsubscribe", "The sender's newest mail offers no safe way to unsubscribe.");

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
            if (!(await server.FindAsync(mail[0].Folder, [mail[0].Id], ct)).TryGetValue(mail[0].Id, out var uid)) return Error.Conflict("mail.not_found", "This mail does not exist any more.");
            var head = await server.ListHeadersAsync(mail[0].Folder, uid, ct);
            var ways = UnsubscribeHeader.Read(head.Unsubscribe, head.Post, head.Authentication);
            return ways.Any ? new UnsubscribeOffer(mail[0].Account, mail[0].From, ways) : NoWay;
        }
        catch (MailServerException) { return Organize.Organizer.ServerFailed; }
    }
}
