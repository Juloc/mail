using Base.Ui;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>What a list of mail needs to be drawn: the place, what the person chose (filter, search), the answer, and whether deleting for good is switched on. The page and its live part draw the same markup from it.</summary>
public sealed record MailListView(Place Place, string Filter, string Search, MailList List, Guid? Account = null, bool DeleteForever = false);

/// <summary>A place of the menu that lists mail: its role (the key of the place for <see cref="ListMail"/>), its address, its text key and its mark.</summary>
public sealed record Place(string Role, string Path, string Key, string Icon)
{
    public static readonly Place Inbox = new("inbox", "/", "inbox", Ic.Inbox), Drafts = new("drafts", "/drafts", "drafts", Ic.Edit), Sent = new("sent", "/sent", "sent", Ic.Share),
        Starred = new("starred", "/starred", "starred", Ic.Star), Trash = new("trash", "/trash", "trash", Ic.Trash);

    public static readonly Place[] All = [Inbox, Drafts, Sent, Starred, Trash];

    /// <summary>The place of a role; the inbox for anything that is no place (a query is never trusted).</summary>
    public static Place Of(string? role) => All.FirstOrDefault(p => p.Role == role) ?? Inbox;
}

/// <summary>
/// The list of mail as the reworked mockup shows it (<c>docs/mockups/inbox.html</c>): base's explorer table with a search and the filter chips in its bar. On a wide screen one line per mail (unread dot, sender, subject with the
/// clip and the snippet, date, star); on a phone two lines (sender and date, then subject). Subjects, senders and snippets come from outside and are always written as text (SEC-05). Slice D.
/// </summary>
public static class MailTable
{
    // an unread mail is written in bold (base's strong) and says so to a screen reader; no look of the app's own
    private static void Unread(ref Html h, MailRow r, bool on)
    {
        if (on && !r.Seen) h.Open(Tag.Strong);
    }

    private static void EndUnread(ref Html h, MailRow r, bool on)
    {
        if (on && !r.Seen) h.Close(Tag.Strong);
    }

    // a phone row (base's PhoneOrder and OwnLine): the sender, then the subject on a line of its own, then the first words on one, then date, account and marks side by side
    private static Column<MailRow>[] Columns(bool chip, string here)
    {
        var from = new Column<MailRow>("mail.col.from", static (ref Html h, MailRow r) =>
        {
            Unread(ref h, r, true);
            if (!r.Seen) { h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.unread"); h.Close(Tag.Span); }
            h.Open(Tag.Span); h.Set(Attr.Title, r.From); h.Text(SenderName.Of(r.From)); h.Close(Tag.Span);
            EndUnread(ref h, r, true);
        })
        {
            Width = ColumnWidth.Medium,
            // the row's title opens the mail; a mail without a lasting id has no address of its own, so no link
            Link = (ref Html h, MailRow r) => { if (Mail.Reading.MailLink.CanOpen(r.GmailId)) h.Set(Attr.Href, Mail.Reading.MailLink.To(r.AccountId, r.GmailId, here)); },
        };
        var subject = new Column<MailRow>("mail.col.subject", static (ref Html h, MailRow r) =>
        {
            Unread(ref h, r, true);
            if (r.Subject.Length == 0) h.T("mail.nosubject"); else h.Text(r.Subject);
            EndUnread(ref h, r, true);
        }) { OwnLine = true, PhoneOrder = 1 };
        var snippet = new Column<MailRow>("mail.col.snippet", static (ref Html h, MailRow r) => { if (r.Snippet.Length > 0) { h.Open(Tag.Span); h.Class("muted"); h.Text(r.Snippet); h.Close(Tag.Span); } }) { From = ColumnFrom.L, OwnLine = true, PhoneOrder = 2 };
        var account = new Column<MailRow>("mail.col.account", static (ref Html h, MailRow r) => { if (r.AccountName.Length > 0) { h.Open(Tag.Span); h.Class("badge"); h.Class("no"); h.Text(r.AccountName); h.Close(Tag.Span); } }) { From = ColumnFrom.M, PhoneOrder = 4, Width = ColumnWidth.Medium };
        var date = new Column<MailRow>("mail.col.date", static (ref Html h, MailRow r) => { Unread(ref h, r, true); h.Stamp(r.Date); EndUnread(ref h, r, true); }) { PhoneOrder = 3, Width = ColumnWidth.Medium };
        // the clip and the star only show (starring is an action of the row menu and of the pill, F2)
        var marks = new Column<MailRow>("mail.col.marks", static (ref Html h, MailRow r) =>
        {
            if (r.HasAttachments) { Icon.Write(ref h, Ic.Paperclip); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.attachments"); h.Close(Tag.Span); }
            if (r.Starred) { Icon.Write(ref h, Ic.Star); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.starred"); h.Close(Tag.Span); }
        }) { From = ColumnFrom.M, PhoneOrder = 5, Width = ColumnWidth.Narrow };
        return chip ? [from, subject, snippet, account, date, marks] : [from, subject, snippet, date, marks];
    }

    /// <summary>The address of the list with the filter, the search and a cursor kept; an empty value is left out.</summary>
    public static string Address(Place place, string filter, string search, string? after = null, Guid? account = null)
    {
        var parts = new List<string>(3);
        if (filter != "all") parts.Add("filter=" + filter);
        if (search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(search));
        if (account is { } a) parts.Add("account=" + a.ToString("D"));
        if (after is not null) parts.Add("after=" + Uri.EscapeDataString(after));
        return place.Path + (parts.Count == 0 ? "" : "?" + string.Join('&', parts));
    }

    /// <summary>The address of the live part for this view (what the region asks again when new mail came); the same place, filter, search and cursor.</summary>
    public static string PartAddress(Place place, string filter, string search, string? after, Guid? account = null)
    {
        var parts = new List<string> { "place=" + place.Role };
        if (filter != "all") parts.Add("filter=" + filter);
        if (search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(search));
        if (account is { } a) parts.Add("account=" + a.ToString("D"));
        if (after is not null) parts.Add("after=" + Uri.EscapeDataString(after));
        return "/mail/list?" + string.Join('&', parts);
    }

    /// <summary>The address the actions of the list post to (F2): the same list again afterwards, so the toast and its Undo stand on the page the person was on.</summary>
    public const string ActAddress = "/mail/act";

    /// <summary>
    /// What the chosen rows can be done with, per place (F2): in the trash restore and delete for good, anywhere else move, read, unread, star, unstar and trash, and in the inbox archive too. The same actions stand in the page's pill
    /// (<see cref="MailPlacePage"/>) and, without script, as buttons under the table. A row of a server search has no id of the cache and cannot be chosen.
    /// </summary>
    public static TableSelection<MailRow> Selection(Place place, string here, bool deleteForever)
    {
        BulkAction[] actions = place.Role == "trash"
            ? deleteForever ? [new BulkAction("org.restore", MailActions.Restore, Ic.Refresh), new BulkAction("org.delete_forever", MailActions.DeleteForever, Ic.Trash, ButtonKind.QuietDanger)]
                : [new BulkAction("org.restore", MailActions.Restore, Ic.Refresh)]
            : [new BulkAction("org.move", MailActions.Move, Ic.Folder), new BulkAction("org.read", MailActions.Read, Ic.Eye),
               new BulkAction("org.unread", MailActions.Unread, Ic.EyeOff), new BulkAction("org.star", MailActions.Star, Ic.Star), new BulkAction("org.unstar", MailActions.Unstar, Ic.Minus),
               new BulkAction("org.trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger)];
        if (place.Role == "inbox") actions = [new BulkAction("org.archive", MailActions.Archive, Ic.Archive), .. actions];     // archive takes a mail out of the inbox, so it stands only there
        return new TableSelection<MailRow>(ActAddress + "?next=" + Uri.EscapeDataString(here), "m", static (ref Html h, MailRow r) => h.SetValue(Attr.Value, r.RowId), actions)
        { Choosable = static r => r.RowId != Guid.Empty, Dialog = true };
    }

    /// <summary>The "⋮" of a row (F2): the same single actions, one form post each, the row's id and the page's address filled in by script (one template for all rows, PERF-04).</summary>
    public static TableMenu<MailRow> RowMenu(Place place, bool deleteForever)
    {
        static MenuItem Act(string key, string action, string icon, bool danger = false) =>
            MenuItem.Post(key, ActAddress, icon, danger, ("do", action), ("m", TableMenu<MailRow>.IdMark), ("next", TableMenu<MailRow>.HereMark));
        MenuItem[] items = place.Role == "trash"
            ? deleteForever ? [Act("org.restore", MailActions.Restore, Ic.Refresh), MenuItem.Separator(), Act("org.delete_forever", MailActions.DeleteForever, Ic.Trash, danger: true)]
                : [Act("org.restore", MailActions.Restore, Ic.Refresh)]
            : [Act("org.move", MailActions.Move, Ic.Folder), MenuItem.Separator(),
               Act("org.read", MailActions.Read, Ic.Eye), Act("org.unread", MailActions.Unread, Ic.EyeOff), Act("org.star", MailActions.Star, Ic.Star), Act("org.unstar", MailActions.Unstar, Ic.Minus), MenuItem.Separator(),
               Act("org.trash", MailActions.Trash, Ic.Trash, danger: true)];
        if (place.Role == "inbox") items = [Act("org.archive", MailActions.Archive, Ic.Archive), .. items];
        return new TableMenu<MailRow>(static r => r.RowId, items);
    }

    public static IComponent Build(MailListView v, string? after)
    {
        var (place, filter, search, list, account, deleteForever) = v;
        var accounts = list.Accounts ?? [];
        var several = accounts.Count > 1;
        var filtered = filter != "all" || search.Length > 0;
        IComponent empty = filtered
            ? new EmptyState(Ic.Search, "mail.none.title", "mail.none.text")
            : list.Synced ? new EmptyState(place.Icon, place.Key + ".empty", "mail.empty.text") : new EmptyState(place.Icon, place.Key + ".empty", place.Key + ".empty.text");
        List<(string, string)> keep = filter == "all" ? [] : [("filter", filter)];
        if (account is { } chosen) keep.Add(("account", chosen.ToString("D")));
        List<IComponent> head =
        [
            new Toolbar("mail.search", place.Path) { SearchValue = search, SearchPlaceholderKey = "mail.search", Keep = keep },
            new Chips("mail.filter", [.. MailQuery.Filters.Select(f => new Chip(Address(place, f, search, null, account), "mail.filter." + f, On: f == filter))]),
        ];
        // the chips of the accounts only when the person has more than one: "all" first, then each by its name
        if (several) head.Add(new Chips("mail.accounts", [new Chip(Address(place, filter, search), "mail.account.all", On: account is null), .. accounts.Select(a => new Chip(Address(place, filter, search, null, a.Id), null, On: account == a.Id, Text: a.Label))]));
        var bar = new El(Tag.Div, [.. head]).Class("table-bar-head");
        var foot = new El(Tag.Div, new Pager(list.Items.Next is { } next ? Address(place, filter, search, next, account) : null)).Class("table-foot-row");
        return new Table<MailRow>(list.Items.Items, Columns(several, Address(place, filter, search, after, account)), place.Key + ".empty")
        {
            LabelKey = "mail.list",
            Explorer = true,
            Key = "mail",
            Head = bar,
            KeepHeadWhenEmpty = filtered,
            Foot = foot,
            Empty = empty,
            Selection = Selection(place, Address(place, filter, search, after, account), deleteForever),
            RowMenu = RowMenu(place, deleteForever),
        };
    }
}
