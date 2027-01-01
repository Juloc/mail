using Base.Core;
using Base.Ui;
using Mail.Inbox;
using Mail.Places;
using Place = Mail.Places.Place;
using Microsoft.AspNetCore.WebUtilities;

namespace Mail.Reading;

/// <summary>
/// The list an opened mail was opened from, as its address <c>from</c> says it (place, search, filters, page), and the mail that is open. An address that is no list of mail of this app is the inbox. Whose mail is listed is
/// decided by <see cref="ListMail"/>, which names the caller: an account or a mail of another person named here shows and marks nothing. <paramref name="Page"/> is the page the list starts on; <paramref name="Locate"/>: when the
/// open mail is not on it (new mail came), the page it is on.
/// </summary>
internal sealed record Beside(Place Place, ListChoice Choice, string From, Guid Account, string Id, int Page = 1, bool Locate = false, int Size = ListPlace.DefaultSize, Box? Box = null)
{
    public static Beside Of(Guid owner, string? from, Guid account, string id)
    {
        var back = MailLink.Back(from);
        var parts = back.Split('?', 2);
        var box = BoxMenu.Find(owner, parts[0]);
        if ((Place.All.FirstOrDefault(p => p.Path == parts[0]) ?? (box is null ? null : Place.OfBox(box))) is not { } place) return new Beside(Place.Inbox, ListChoice.None, back, account, id);
        var query = QueryHelpers.ParseQuery(parts.Length > 1 ? parts[1] : "");
        string? One(string name) => query.TryGetValue(name, out var v) ? v.FirstOrDefault() : null;
        IEnumerable<string> All(string name) => query.TryGetValue(name, out var v) ? v.OfType<string>() : [];
        return new Beside(place, ListChoice.Read(One, All).In(place), back, account, id, MailPages.Asked(One("page")), Box: box);
    }

    /// <summary>The same question the list page asks, with the remembered answer for a search.</summary>
    public MailQuery Query => Choice.Query(Place, Page, Size) with { Remembered = true, Open = new OpenMail(Account, Id, Locate) };

    /// <summary>The address of the list without a page: what names it (its scroll place, the id of its rows).</summary>
    public string Address => ListAddress.Of(Place, Choice);

    private string Part => "/mail/beside?account=" + Account.ToString("D") + "&id=" + Uri.EscapeDataString(Id) + "&from=" + Uri.EscapeDataString(Address);

    /// <summary>The address of the live part of this list, for the page shown.</summary>
    public string PartAddress(int page) => Part + "&size=" + Size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&page=" + page.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The pager of the list beside the mail (base's numbered pager, without the key "Page x of y"): the rows go on both ways, each further page asked of the live part. Its links without script are this mail's page with
    /// <c>page</c>. It stands after the live part, so new mail never starts it over.
    /// </summary>
    public IComponent? Pager(MailList list) => list.Items.Items.Count == 0 ? null
        : Base.Ui.Pager.Numbered(ListPlace.At("beside", list.Number, Size, list.Total, MailLink.To(Account, Id, Address)), SplitList.RowsId(Address), Part);

    /// <summary>The rows beside the mail, the open one marked: the list page's rows (<see cref="MailListRows"/>) without gestures.</summary>
    public IComponent Rows(MailList list, bool mayWrite, bool deleteForever) =>
        new MailListRows(new MailListView(Place, Choice, list), (Account, Id), gestures: false, mayWrite ? new RowSteps(deleteForever, Swap: false) : null);
}

/// <summary>The list beside an opened mail as a part, for its live region: new mail appears without a reload. Only the caller's mail, as on the list page.</summary>
// the rows of fifty mails with their actions, as the list page has them
[Part("/mail/beside", "mail.read"), Budget(Kb = 240)]
public sealed class MailBesidePart(ListMail list, Mail.Organize.OrganizeSwitches switches) : Part
{
    private Beside _beside = Beside.Of(Guid.Empty, null, Guid.Empty, "");
    private MailList _list = new(new Base.Core.Page<MailRow>([], null), false, null);
    private bool _mayWrite;

    public override async ValueTask Load(PageContext c)
    {
        _mayWrite = c.Allows("mail.write");
        _beside = Beside.Of(c.Caller!.UserId, c.Query("from"), Guid.TryParse(c.Query("account"), out var account) ? account : Guid.Empty, c.Query("id") ?? "")
            with { Page = MailPages.Asked(c.Query("page")), Size = MailPages.Size(c) };
        var result = await c.Run(list, _beside.Query);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _list = result.Value;
    }

    public override IComponent Define() => _beside.Rows(_list, _mayWrite, switches.DeleteForever);
}
