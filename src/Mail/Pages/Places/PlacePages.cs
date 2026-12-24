using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Inbox;
using Mail.Outbox;

namespace Mail.Places;

/// <summary>
/// A place of Mail that lists mail (slice D): the inbox, drafts, sent, starred and trash share this class and differ in the place they name. The list comes from the cache by <see cref="ListMail"/> (numbered pages with
/// "Page x of y" that go on by themselves, LIST-01), a search text goes to the server's own search, answered in pages alike. The list stands in a live region: when the sync brings new mail the region asks <see cref="MailListPart"/> again, so new mail appears without a reload.
/// Each place is its own class with its own address (PAGE-01). Without script the page is this state.
/// </summary>
public abstract class MailPlacePage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, Place place) : Page
{
    private OutboxState _outbox = new(0, null, 0, null);
    private Place _place = place;
    private MailListView _view = new(place, ListChoice.None, new MailList(new Base.Core.Page<MailRow>([], null), false, null));
    private ListPlace _pages = ListPlace.At(MailPages.Key, 1, ListPlace.DefaultSize, 0, "/");
    private FailedStep? _failed;
    private IComponent? _gone;

    /// <summary>The place an address names; null when there is none (the page has then said so).</summary>
    protected virtual ValueTask<Place?> PlaceAsync(PageContext c) => ValueTask.FromResult<Place?>(_place);

    private void Title(PageBody page) { if (_place.Name is { } name) page.TitleOf(name); else page.Title(_place.Key + ".title"); }

    public override async ValueTask Load(PageContext c)
    {
        if (await PlaceAsync(c) is not { } named) return;
        _place = named;
        _failed = FailedStep.Read(c);
        _gone = Gone.Notice(c);
        var choice = ListChoice.Read(c).In(named);
        var result = await c.Run(list, choice.Query(named, MailPages.Asked(c.Query("page")), MailPages.Size(c)));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(named, choice, result.Value, switches.DeleteForever);
        _pages = ListPlace.Of(c, MailPages.Key, result.Value.Total);
        var waiting = await c.Run(outbox, default);
        if (waiting.Ok) _outbox = waiting.Value;
    }

    public override void Define(PageBody page)
    {
        Title(page);
        page.Add(new ComposeScripts());
        page.Add(new MailMove());
        if (_gone is not null) page.Add(_gone);
        if (_failed is { } step) page.Add(step.Notice(_view.List.Accounts ?? []));
        // a mail that will not leave by itself is a fault the person must see at once, so it stands above the list and not behind the three dots (DECISIONS 38); the oldest opens
        if (_outbox.FirstFailed is { } failed) page.Add(new Notice("danger", new CountLink("/compose?outbox=" + failed.ToString("D"), "outbox.failed_n", _outbox.Failed) { Plain = true }));
        page.Add(new LiveRegion("mail", MailTable.PartAddress(_view, _pages.Size), "/api/live/mail", MailTable.Build(_view), new MailRows(_view.Number)));
        // the pager stands outside the live part, so new mail never starts it over
        page.Add(Pager.Numbered(_pages, MailPages.RowsId));
        if (_view.List.More) page.Add(new Muted("search.more"));          // a search shows the newest thousand
        // "New mail": the button in the head on a wide screen, the round button on a phone (the first primary link of a pill bar that opted in, base's ActionBar)
        // a list of one account (its folder, or the filter "Konto" on one) writes from that account
        var from = _view.Place.Account ?? (_view.Choice.Accounts is [var only] ? only : null);
        List<IComponent> actions = [new LinkButton(from is { } account ? "/compose?account=" + account.ToString("D") : "/compose", "compose.new", ButtonKind.Primary) { IconName = Ic.Plus }];
        if (_pages.Pages > 1) actions.Add(new PageKey(_pages));          // "Page x of y", behind the dots on a phone
        // mails that wait after a failed try: Mail goes on by itself, so this is only a hint behind the dots
        if (_outbox.FirstWaiting is { } held) actions.Add(new CountLink("/compose?outbox=" + held.ToString("D"), "outbox.waiting_n", _outbox.Waiting));
        // F2: ticked rows turn the pill into "N chosen" with the actions of the place (base's selection in the pill)
        var sel = MailTable.Selection(_place, MailTable.Address(_view.Place, _view.Choice, _view.Number), _view.DeleteForever);
        page.Add(new ActionBar(null, null, [.. actions]) { Pill = true, InHeadWide = true, SelectionForm = sel.FormId, SelectionActions = sel.PillActions() });
    }
}

// Budget: 140 kB for fifty mails with first words that use a wide screen, beside a menu of fifty folders (measured 23 Dec; the wire carries a tenth of it). Trips = 4 on the five places: the list and the outbox are three trips with the session's, and while the person writes a mail the writing window asks its one question beside them (base decision 930).
[Page("/", "mail.read"), Budget(Trips = 4, Kb = 140)] public sealed class InboxPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Inbox);
[Page("/drafts", "mail.read"), Budget(Trips = 4, Kb = 140)] public sealed class DraftsPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Drafts);
[Page("/sent", "mail.read"), Budget(Trips = 4, Kb = 140)] public sealed class SentPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Sent);
[Page("/starred", "mail.read"), Budget(Trips = 4, Kb = 140)] public sealed class StarredPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Starred);
[Page("/trash", "mail.read"), Budget(Trips = 4, Kb = 140)] public sealed class TrashPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Trash);

/// <summary>The list of a place as a part, for the live region of the page: the same markup, asked again when the stream says the mail changed. The place, search, filters, page and rows of a page are in its address.</summary>
[Part("/mail/list", "mail.read")]
public sealed class MailListPart(ListMail list, Mail.Organize.OrganizeSwitches switches) : Part
{
    private MailListView _view = new(Place.Inbox, ListChoice.None, new MailList(new Base.Core.Page<MailRow>([], null), false, null));

    public override async ValueTask Load(PageContext c)
    {
        var place = c.Query("box") is { } path && BoxMenu.Find(c.Caller!.UserId, path) is { } box ? Place.OfBox(box) : Place.Of(c.Query("place"));
        var choice = ListChoice.Read(c).In(place);
        var result = await c.Run(list, choice.Query(place, MailPages.Asked(c.Query("page")), MailPages.Size(c)));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(place, choice, result.Value, switches.DeleteForever);
    }

    public override IComponent Define() => new Rows(MailTable.Build(_view), new MailRows(_view.Number));

    private sealed class Rows(IComponent table, IComponent marker) : IComponent
    {
        public void Write(ref Html h) { table.Write(ref h); marker.Write(ref h); }
    }
}
