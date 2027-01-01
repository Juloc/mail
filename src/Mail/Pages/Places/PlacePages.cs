using Base.Ui;
using Base.Web.Settings;
using Mail.Components;
using Mail.Compose;
using Mail.Inbox;
using Mail.Outbox;

namespace Mail.Places;

/// <summary>
/// A place of Mail that lists mail (slice D): the inbox, drafts, sent, starred and trash share this class and differ in the place they name. The list comes from the cache by <see cref="ListMail"/> (numbered pages with
/// "Page x of y" that go on by themselves, LIST-01), a search text goes to the server's own search, answered in pages alike. The list stands in a live region: when the sync brings new mail the region asks <see cref="MailListPart"/> again, so new mail appears without a reload.
/// Each place is its own class with its own address (PAGE-01). Without script the page is this state.
/// The left column is <see cref="MailColumn"/>, the same as beside an opened mail; where the reading pane stands is the person's <see cref="Arrangement"/> (the link of the view switch carries <c>pane=</c>, which is stored and
/// left out of the address).
/// </summary>
public abstract class MailPlacePage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save, Place place) : Page
{
    private OutboxState _outbox = new(0, null, 0, null);
    private Place _place = place;
    private MailListView _view = new(place, ListChoice.None, new MailList(new Base.Core.Page<MailRow>([], null), false, null));
    private bool _mayWrite;
    private ListPlace _pages = ListPlace.At(MailPages.Key, 1, ListPlace.DefaultSize, 0, "/");
    private FailedStep? _failed;
    private IComponent? _gone;

    /// <summary>The place an address names; null when there is none (the page has then said so).</summary>
    protected virtual ValueTask<Place?> PlaceAsync(PageContext c) => ValueTask.FromResult<Place?>(_place);

    private void Title(PageBody page) { if (_place.Name is { } name) page.TitleOf(name); else page.Title(_place.Key + ".title"); }

    public override async ValueTask Load(PageContext c)
    {
        if (await PaneChoice.TakeAsync(c, save, PaneChoice.Without(c))) return;
        if (await PlaceAsync(c) is not { } named) return;
        _place = named;
        _mayWrite = c.Allows("mail.write");
        _failed = FailedStep.Read(c);
        _gone = Gone.Notice(c);
        var choice = ListChoice.Read(c).In(named);
        var result = await c.Run(list, choice.Query(named, MailPages.Asked(c.Query("page")), MailPages.Size(c)));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(named, choice, result.Value);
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
        var (place, choice, rows) = _view;
        var accounts = rows.Accounts ?? [];
        List<IComponent> column = [];
        if (MailColumn.Tabs(place, choice, accounts) is { } tabs) column.Add(tabs);
        List<IComponent> list = [new LiveRegion("mail", ListAddress.Part(_view, _pages.Size), "/api/live/mail", new MailListRows(_view, null, _mayWrite, _mayWrite ? new RowSteps(switches.DeleteForever, Swap: true) : null))];
        // the pager stands outside the live part, so new mail never starts it over
        if (rows.Items.Items.Count > 0) list.Add(Pager.Numbered(_pages, SplitList.RowsId(ListAddress.Of(place, choice))));
        column.Add(new SwapPart(RowSteps.Part, [.. list]));
        if (rows.More) column.Add(new Muted("search.more"));          // a search shows the newest thousand
        var bar = MailColumn.Bar(place, choice, accounts, rows.Pane, place.Path);
        if (rows.Pane == Arrangement.Off)
        {
            // the list alone, in a pane of base's open look (its rows' stylesheet comes with the SplitView)
            page.Add(bar);
            page.Add(new SplitView(null, new SplitPane(new MailColumn.Stack(column))) { Look = SplitLook.Open });
        }
        else
        {
            page.Add(new SplitView(
                new SplitPane(new MailColumn.Stack(column)) { TitleKey = place.Name is null ? place.Key + ".title" : null, Title = place.Name, Bar = bar },
                new SplitPane(new EmptyState(Ic.Inbox, "mail.none_open")))
            { Look = SplitLook.Open, Alone = SplitAlone.List, Divider = rows.Pane == Arrangement.Below ? SplitDivider.Below : SplitDivider.Side });
        }
        // "New mail": the button in the head on a wide screen, the round button on a phone (the first primary link of a pill bar that opted in, base's ActionBar)
        // a list of one account (its folder, or the filter "Konto" on one) writes from that account
        var from = place.Account ?? (choice.Accounts is [var only] ? only : null);
        List<IComponent> actions = [new LinkButton(from is { } account ? "/compose?account=" + account.ToString("D") : "/compose", "compose.new", ButtonKind.Primary) { IconName = Ic.Plus }];
        if (_pages.Pages > 1) actions.Add(new PageKey(_pages));          // "Page x of y", behind the dots on a phone
        // mails that wait after a failed try: Mail goes on by itself, so this is only a hint behind the dots
        if (_outbox.FirstWaiting is { } held) actions.Add(new CountLink("/compose?outbox=" + held.ToString("D"), "outbox.waiting_n", _outbox.Waiting));
        // F2: chosen rows turn the pill into "N chosen" with the actions of the place; the rows' check boxes belong to the form "sel", which a swipe sends too
        var chosen = _mayWrite ? Selection(place, switches.DeleteForever) : null;
        page.Add(new ActionBar(null, null, [.. actions]) { Pill = true, SelectionForm = chosen is null ? null : MailListRows.SelectForm, SelectionActions = chosen });
        if (chosen is not null)
            // "threads": a chosen row stands for its conversation (the swipes send this form too)
            page.Add(new Form(ListAddress.Act + "?next=" + Uri.EscapeDataString(ListAddress.Of(place, choice, _view.Number)), choice.Grouped(place) ? [new HiddenField("threads", "1"), new NoScriptKeys(chosen)] : [new NoScriptKeys(chosen)]) { Id = MailListRows.SelectForm, Layout = "" });
    }

    /// <summary>
    /// What the chosen rows can be done with, per place (F2): in the trash restore (and delete for good, when that is switched on), anywhere else move, read, unread, star, unstar and trash, and in the inbox archive too.
    /// </summary>
    private static IReadOnlyList<IComponent> Selection(Place place, bool deleteForever)
    {
        static Button Key(string key, string action, string icon, ButtonKind kind = ButtonKind.Quiet) => new(key, kind) { FormId = MailListRows.SelectForm, Name = "do", Value = action, IconName = icon };
        if (place.Role == "trash")
            return deleteForever ? [Key("org.restore", MailActions.Restore, Ic.Undo), Key("org.delete_forever", MailActions.DeleteForever, Ic.Trash, ButtonKind.QuietDanger)]
                : [Key("org.restore", MailActions.Restore, Ic.Undo)];
        List<IComponent> keys =
        [
            Key("org.move", MailActions.Move, Ic.Folder), Key("org.read", MailActions.Read, Ic.Eye), Key("org.unread", MailActions.Unread, Ic.EyeOff),
            Key("org.star", MailActions.Star, Ic.StarLine), Key("org.unstar", MailActions.Unstar, Ic.Star), Key("org.trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger),
        ];
        if (place.Role == "inbox") keys.Insert(0, Key("org.archive", MailActions.Archive, Ic.Archive));          // archive takes a mail out of the inbox, so it stands only there
        return keys;
    }

    /// <summary>Without script the rows show their check boxes and these keys send the form; with script the selection stands in the pill.</summary>
    private sealed class NoScriptKeys(IReadOnlyList<IComponent> keys) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.Noscript); h.Open(Tag.Div); h.Class("cluster"u8);
            foreach (var key in keys) key.Write(ref h);
            h.Close(Tag.Div); h.Close(Tag.Noscript);
        }
    }
}

// Budget: 240 kB for fifty mails with first words, each with the small form of its row's actions (about 1.2 kB a row), beside a menu of fifty folders (measured 1 Jan; the wire carries a tenth of it). Trips = 4 on the five places: the list and the outbox are three trips with the session's, and while the person writes a mail the writing window asks its one question beside them (base decision 930).
[Page("/", "mail.read"), Budget(Trips = 4, Kb = 240)] public sealed class InboxPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save) : MailPlacePage(list, outbox, switches, save, Place.Inbox);
[Page("/drafts", "mail.read"), Budget(Trips = 4, Kb = 240)] public sealed class DraftsPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save) : MailPlacePage(list, outbox, switches, save, Place.Drafts);
[Page("/sent", "mail.read"), Budget(Trips = 4, Kb = 240)] public sealed class SentPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save) : MailPlacePage(list, outbox, switches, save, Place.Sent);
[Page("/starred", "mail.read"), Budget(Trips = 4, Kb = 240)] public sealed class StarredPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save) : MailPlacePage(list, outbox, switches, save, Place.Starred);
[Page("/trash", "mail.read"), Budget(Trips = 4, Kb = 240)] public sealed class TrashPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, SaveSettings save) : MailPlacePage(list, outbox, switches, save, Place.Trash);

/// <summary>The list of a place as a part, for the live region of the page: the same markup, asked again when the stream says the mail changed. The place, search, filters, page and rows of a page are in its address.</summary>
[Part("/mail/list", "mail.read"), Budget(Kb = 240)]
public sealed class MailListPart(ListMail list, Mail.Organize.OrganizeSwitches switches) : Part
{
    private MailListView _view = new(Place.Inbox, ListChoice.None, new MailList(new Base.Core.Page<MailRow>([], null), false, null));
    private bool _mayWrite;

    public override async ValueTask Load(PageContext c)
    {
        var place = c.Query("box") is { } path && BoxMenu.Find(c.Caller!.UserId, path) is { } box ? Place.OfBox(box) : Place.Of(c.Query("place"));
        var choice = ListChoice.Read(c).In(place);
        var result = await c.Run(list, choice.Query(place, MailPages.Asked(c.Query("page")), MailPages.Size(c)));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(place, choice, result.Value);
        _mayWrite = c.Allows("mail.write");
    }

    public override IComponent Define() => new MailListRows(_view, null, _mayWrite, _mayWrite ? new RowSteps(switches.DeleteForever, Swap: true) : null);
}
