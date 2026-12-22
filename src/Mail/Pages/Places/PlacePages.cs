using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Inbox;
using Mail.Outbox;

namespace Mail.Places;

/// <summary>
/// A place of Mail that lists mail (slice D): the inbox, drafts, sent, starred and trash share this class and differ in the place they name. The list comes from the cache by <see cref="ListMail"/> (50 a page, by cursor,
/// LIST-01), a search text goes to the server's own search. The list stands in a live region: when the sync brings new mail the region asks <see cref="MailListPart"/> again, so new mail appears without a reload.
/// Each place is its own class with its own address (PAGE-01). Without script the page is this state.
/// </summary>
public abstract class MailPlacePage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches, Place place) : Page
{
    private OutboxState _outbox = new(0, null, 0, null);
    private MailListView _view = new(place, "all", "", new MailList(new Base.Core.Page<MailRow>([], null), false, null));
    private string? _after;
    private Guid? _account;

    public override async ValueTask Load(PageContext c)
    {
        var filter = MailQuery.Filters.Contains(c.Query("filter")) ? c.Query("filter")! : "all";
        var search = (c.Query("q") ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        _after = string.IsNullOrEmpty(c.Query("after")) ? null : c.Query("after");
        _account = Guid.TryParse(c.Query("account"), out var account) ? account : null;
        var result = await c.Run(list, new MailQuery(place.Role, _after, Base.Core.PageRequest.DefaultLimit, filter, search, _account));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(place, filter, search, result.Value, _account, switches.DeleteForever);
        var waiting = await c.Run(outbox, default);
        if (waiting.Ok) _outbox = waiting.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title(place.Key + ".title");
        // a mail that will not leave by itself is a fault the person must see at once, so it stands above the list and not behind the three dots (DECISIONS 38); the oldest opens
        if (_outbox.FirstFailed is { } failed) page.Add(new Notice("danger", new CountLink("/compose?outbox=" + failed.ToString("D"), "outbox.failed_n", _outbox.Failed) { Plain = true }));
        page.Add(new LiveRegion("mail", MailTable.PartAddress(_view.Place, _view.Filter, _view.Search, _after, _view.Account), "/api/live/mail", MailTable.Build(_view, _after)));
        // "New mail": the button in the head on a wide screen, the round button on a phone (the first primary link of a pill bar that opted in, base's ActionBar)
        List<IComponent> actions = [new LinkButton("/compose", "compose.new", ButtonKind.Primary) { IconName = Ic.Plus }];
        // mails that wait after a failed try: Mail goes on by itself, so this is only a hint behind the dots
        if (_outbox.FirstWaiting is { } held) actions.Add(new CountLink("/compose?outbox=" + held.ToString("D"), "outbox.waiting_n", _outbox.Waiting));
        // F2: ticked rows turn the pill into "N chosen" with the actions of the place (base's selection in the pill)
        var sel = MailTable.Selection(place, MailTable.Address(_view.Place, _view.Filter, _view.Search, _after, _view.Account), _view.DeleteForever);
        page.Add(new ActionBar(null, null, [.. actions]) { Pill = true, InHeadWide = true, SelectionForm = sel.FormId, SelectionActions = sel.PillActions() });
    }
}

[Page("/", "mail.read")] public sealed class InboxPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Inbox);
[Page("/drafts", "mail.read")] public sealed class DraftsPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Drafts);
[Page("/sent", "mail.read")] public sealed class SentPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Sent);
[Page("/starred", "mail.read")] public sealed class StarredPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Starred);
[Page("/trash", "mail.read")] public sealed class TrashPage(ListMail list, ReadOutboxState outbox, Mail.Organize.OrganizeSwitches switches) : MailPlacePage(list, outbox, switches, Place.Trash);

/// <summary>The list of a place as a part, for the live region of the page: the same markup, asked again when the stream says the mail changed. The place, filter, search and cursor are in its address.</summary>
[Part("/mail/list", "mail.read")]
public sealed class MailListPart(ListMail list, Mail.Organize.OrganizeSwitches switches) : Part
{
    private MailListView _view = new(Place.Inbox, "all", "", new MailList(new Base.Core.Page<MailRow>([], null), false, null));
    private string? _after;
    private Guid? _account;

    public override async ValueTask Load(PageContext c)
    {
        var place = Place.Of(c.Query("place"));
        var filter = MailQuery.Filters.Contains(c.Query("filter")) ? c.Query("filter")! : "all";
        var search = (c.Query("q") ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        _after = string.IsNullOrEmpty(c.Query("after")) ? null : c.Query("after");
        _account = Guid.TryParse(c.Query("account"), out var account) ? account : null;
        var result = await c.Run(list, new MailQuery(place.Role, _after, Base.Core.PageRequest.DefaultLimit, filter, search, _account));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = new MailListView(place, filter, search, result.Value, _account, switches.DeleteForever);
    }

    public override IComponent Define() => MailTable.Build(_view, _after);
}

/// <summary>The folders of the mailbox with their unread numbers, as the last sync saw them. The five places show their menu name, the others the name of the label.</summary>
[Page("/folders", "mail.read")]
public sealed class FoldersPage(ListFolders folders) : Page
{
    private IReadOnlyList<FolderRow> _folders = [];

    private static readonly Column<FolderRow>[] Columns =
    [
        new("mail.col.folder", static (ref Html h, FolderRow r) => { if (Roles.Contains(r.Role)) h.T("nav." + r.Role); else h.Text(r.Name); }),
        new("mail.col.account", static (ref Html h, FolderRow r) => h.Text(r.AccountName)),
        new("mail.col.unread", static (ref Html h, FolderRow r) => { if (r.Unread > 0) h.Text(r.Unread.ToString(System.Globalization.CultureInfo.InvariantCulture)); }) { End = true, Width = ColumnWidth.Narrow },
    ];

    private static readonly string[] Roles = ["inbox", "drafts", "sent", "starred", "trash"];

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(folders, new FolderQuery(Guid.TryParse(c.Query("account"), out var account) ? account : null));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _folders = result.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("folders.title");
        page.Add(new Table<FolderRow>(_folders, Columns, "folders.empty") { LabelKey = "folders.title", Empty = new EmptyState(Ic.Folder, "folders.empty", "folders.empty.text") });
    }
}
