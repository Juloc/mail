using Base.Core;
using Base.Ui;
using Base.Web;
using Mail.Places;

namespace Mail.Reading;

/// <summary>
/// One piece of an opened mail, asked by its live region: waits for the reading the page did not wait for and answers with the whole conversation's piece. The caller's own mail only, as on the page; what it shows is marked
/// read as there.
/// </summary>
[Part("/mail/conversation", "mail.read"), Budget(Trips = 8, Kb = 500)]
public sealed class MailConversationPart(ReadConversation read, LiveHub live) : Part
{
    private IReadOnlyList<IComponent> _parts = [];

    public override async ValueTask Load(PageContext c)
    {
        var account = Guid.TryParse(c.Query("account"), out var a) ? a : Guid.Empty;
        var id = c.Query("id") ?? "";
        var back = MailLink.Back(c.Query("from"));
        var all = c.Query("all") == "1";
        var mayWrite = c.Allows("mail.write");
        var result = await c.Run(read, new ConversationQuery(account, id, all, mayWrite));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        var v = result.Value;
        var here = MailLink.To(account, id, back);
        var view = new ConversationView(account, id, back, all ? ConversationView.Older(account, id, back) : here, all, c.Query(LockedFrame.ImagesParam), mayWrite);
        var top = c.Query("half") != ConversationRegion.Rest;
        _parts = top ? view.Top(v) : view.Rest(v, form: true);
        // the list beside may still show the mail as unread
        if (top && mayWrite) live.PublishRegion(Mail.Sync.SyncRound.Topic(c.Caller!.UserId), "mail");
    }

    public override IComponent Define() => new MailColumn.Stack(_parts);
}
