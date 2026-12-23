using Base.Ui;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>What a list of mail needs to be drawn: the place, what the person chose (search and filters), the answer, and whether deleting for good is switched on. The page and its live part draw the same markup from it.</summary>
public sealed record MailListView(Place Place, ListChoice Choice, MailList List, bool DeleteForever = false)
{
    /// <summary>The page shown; 1 for a search.</summary>
    public int Number => List.Number;
}

/// <summary>A place of the menu that lists mail: its role (the key of the place for <see cref="ListMail"/>), its address, its text key and its mark.</summary>
public sealed record Place(string Role, string Path, string Key, string Icon)
{
    public static readonly Place Inbox = new("inbox", "/", "inbox", Ic.Inbox), Drafts = new("drafts", "/drafts", "drafts", Ic.Edit), Sent = new("sent", "/sent", "sent", Ic.Share),
        Starred = new("starred", "/starred", "starred", Ic.Star), Trash = new("trash", "/trash", "trash", Ic.Trash);

    public static readonly Place[] All = [Inbox, Drafts, Sent, Starred, Trash];

    /// <summary>The one account whose folder this is; null: the place holds the mail of every account.</summary>
    public Guid? Account { get; init; }

    /// <summary>The name of a folder of one account with the account ("Posteingang · Privat"), in the person's language; null: the text of <see cref="Key"/>.</summary>
    public string? Name { get; init; }

    /// <summary>A folder of one account. An own folder is named by its id behind a slash, which no role is, so a label called "sent" is not the place "sent".</summary>
    public static Place OfBox(Box box, TextSet words) => OfBox(box) with
    {
        Name = (box.IsMain || box.Role == "junk" ? Base.Web.Notifications.PersonTexts.Plain(words, "nav." + box.Role) : Mail.Components.Shown.Of(box.Name)) + " · " + Mail.Components.Shown.Of(box.AccountName),
    };

    public static Place OfBox(Box box) => All.FirstOrDefault(p => p.Role == box.Role && box.IsMain) is { } known
        ? known with { Path = box.Path, Account = box.AccountId }
        : new Place(MailQuery.Folder(box.FolderId), box.Path, "folder", Ic.Folder) { Account = box.AccountId };

    /// <summary>The place of a role; the inbox for anything that is no place (a query is never trusted).</summary>
    public static Place Of(string? role) => All.FirstOrDefault(p => p.Role == role) ?? Inbox;
}

/// <summary>
/// The list of mail: base's explorer table with base's <see cref="FilterBar"/> in its bar (the search, the states, the accounts when there are several, the days). On a wide screen one line per mail (sender, subject with the
/// first words cut with dots, account, date, the clip and the star); on a phone the sender, then subject and first words on one line, then date, account and marks. Subjects, senders and snippets come from outside and are
/// always written as text (SEC-05). Slice D.
/// </summary>
public static class MailTable
{
    // an unread mail is written in bold (base's strong) and says so to a screen reader; no look of the app's own
    private static void Unread(ref Html h, MailRow r, bool on)
    {
        if (on && !r.Seen) h.Open(Tag.Strong);
    }

    // the time for a mail of today, the short day for an older one, so the column is narrow and the subject keeps the room. Plain words, no <time> element: nothing reads its machine form, and it is written twice a row (PERF-04)
    private static void When(ref Html h, DateTimeOffset at)
    {
        var zone = h.Context.Zone;
        Span<char> when = stackalloc char[Format.BufferSize];
        var today = TimeZoneInfo.ConvertTime(at, zone).Date == TimeZoneInfo.ConvertTime(h.Context.Now, zone).Date;
        h.Text(when[..(today ? Format.Clock(when, at, zone) : Format.ShortDate(when, at, h.Context.Now, zone, h.Texts.Format))]);
    }

    private static void EndUnread(ref Html h, MailRow r, bool on)
    {
        if (on && !r.Seen) h.Close(Tag.Strong);
    }

    /// <summary>The first words of a mail as a row shows them: the line is cut with dots at its width, so no more than a wide screen holds is written (base writes it a second time for the phone, PERF-04), and nothing that shows nothing.</summary>
    internal const int PreviewLength = 140;

    private static ReadOnlySpan<char> Preview(string snippet)
    {
        // what newsletters pad their first words with to push text out of the preview: invisible characters, which only weigh
        if (snippet.AsSpan().IndexOfAny(Invisible) >= 0) snippet = string.Join(' ', string.Concat(snippet.Split(InvisibleChars)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (snippet.Length <= PreviewLength) return snippet;
        var cut = PreviewLength;
        if (char.IsHighSurrogate(snippet[cut - 1])) cut--;
        return snippet.AsSpan(0, cut);
    }

    private static readonly char[] InvisibleChars = ['\u00AD', '\u034F', '\u200B', '\u200C', '\u200D', '\u2060', '\uFEFF', '\u180E', '\u2007'];
    private static readonly System.Buffers.SearchValues<char> Invisible = System.Buffers.SearchValues.Create(InvisibleChars);

    // a phone row (base's PhoneOrder and OwnLine): the sender, then the subject with the first words on a line of its own, then date, account and marks side by side. The subject's line is cut with dots (base's OneLine).
    private static Column<MailRow>[] Columns(bool several, string here, AccountTag tag, bool drafts, bool recipients)
    {
        // sent mail and drafts say whom they are to, every other list who wrote
        var from = new Column<MailRow>(recipients ? "mail.col.to" : "mail.col.from", recipients ? To : From)
        {
            SortKey = MailSort.From,      // where the column is "An", ListMail sorts by the recipient
            Width = ColumnWidth.Medium,
            // the row's title opens the mail; a mail without a lasting id has no address of its own, so no link
            // the row's title opens the mail; a draft opens to be written on
            Link = (ref Html h, MailRow r) =>
            {
                if (!Mail.Reading.MailLink.CanOpen(r.GmailId)) return;
                h.Set(Attr.Href, drafts ? "/compose?account=" + r.AccountId.ToString("D") + "&draft=" + Uri.EscapeDataString(r.GmailId) : Mail.Reading.MailLink.To(r.AccountId, r.GmailId, here));
            },
        };
        var subject = new Column<MailRow>("mail.col.subject", static (ref Html h, MailRow r) =>
        {
            // here and not beside the sender: the menu of a row takes the sender's cell as its heading. A <b> and no span: base writes a "·" between two spans of a phone's own line
            if (!r.Seen) { h.Open(Tag.B); h.Class("sr-only"); h.T("mail.unread"); h.Text(" "); h.Close(Tag.B); }
            Unread(ref h, r, true);
            if (r.Subject.Length == 0) h.T("mail.nosubject"); else h.Text(r.Subject);
            EndUnread(ref h, r, true);
            if (Preview(r.Snippet) is { Length: > 0 } start) { h.Open(Tag.Span); h.Class("muted"); h.Text(" – "); h.Text(start); if (start.Length >= PreviewLength - 1) h.Text("…"); h.Close(Tag.Span); }
        }) { SortKey = MailSort.Subject, OwnLine = true, OneLine = true, PhoneOrder = 1 };
        var account = new Column<MailRow>("mail.col.account", tag.Write) { SortKey = MailSort.Account, From = ColumnFrom.L, PhoneOrder = 3, Width = tag.Width };
        var date = new Column<MailRow>("mail.col.date", static (ref Html h, MailRow r) => { Unread(ref h, r, true); When(ref h, r.Date); EndUnread(ref h, r, true); }) { SortKey = MailSort.Date, PhoneOrder = 2, Width = ColumnWidth.Narrow };
        // the clip and the star only show (starring is an action of the row menu and of the pill, F2)
        var marks = new Column<MailRow>("mail.col.marks", static (ref Html h, MailRow r) =>
        {
            if (r.HasAttachments) { Icon.Write(ref h, Ic.Paperclip); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.attachments"); h.Close(Tag.Span); }
            if (r.Starred) { Icon.Write(ref h, Ic.Star); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.starred"); h.Close(Tag.Span); }
        }) { From = ColumnFrom.M, PhoneOrder = 4, Width = ColumnWidth.Small };
        return several ? [from, subject, account, date, marks] : [from, subject, date, marks];
    }

    // the name alone: the whole address stands on the mail's page, and as a title it weighed 3 kB a page (PERF-04)
    private static void From(ref Html h, MailRow r)
    {
        Unread(ref h, r, true);
        h.Text(SenderName.Of(r.From));
        EndUnread(ref h, r, true);
    }

    private static void To(ref Html h, MailRow r)
    {
        var (first, more) = SenderName.Recipients(r.To);
        if (first.Length == 0) { h.Open(Tag.Span); h.Class("muted"); h.T("mail.no_recipient"); h.Close(Tag.Span); return; }
        Unread(ref h, r, true);
        h.Text(first);
        if (more > 0) { h.Text(" +"); h.Text(more.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        EndUnread(ref h, r, true);
    }

    private static string Join(List<string> parts, ListChoice choice, int page)
    {
        if (choice.Search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(choice.Search));
        foreach (var (name, value) in choice.Pairs()) parts.Add(name + "=" + Uri.EscapeDataString(value));
        if (page > 1) parts.Add("page=" + page.ToString(System.Globalization.CultureInfo.InvariantCulture));          // always the last part
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }

    /// <summary>The address of the list with the search, the filters and a page kept; an empty value is left out.</summary>
    public static string Address(Place place, ListChoice choice, int page = 1) => place.Path + Join([], choice, page);

    /// <summary>The address of the live part for this view (what the region asks again when new mail came): the same place, search, filters, page and rows of a page.</summary>
    public static string PartAddress(MailListView v, int? size)
    {
        List<string> parts = [v.Place.Account is null ? "place=" + v.Place.Role : "box=" + Uri.EscapeDataString(v.Place.Path)];
        if (size is { } rows && rows != ListPlace.DefaultSize) parts.Add("size=" + rows.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "/mail/list" + Join(parts, v.Choice, v.Number);
    }

    // the bar of the table: base's filter bar. The account filter only when the person has more than one; accounts an address names are kept all the same
    private static FilterBar Filters(Place place, ListChoice choice, IReadOnlyList<AccountChip> accounts)
    {
        var filters = new List<FilterItem>(3)
        {
            FilterItem.Multi("state", "mail.state", [.. MailQuery.AllStates.Select(s => new CheckRow(s, "mail.filter." + s, choice.States.Contains(s)))]),
        };
        var several = accounts.Count > 1 && place.Account is null;
        if (several) filters.Add(FilterItem.Multi("account", "mail.col.account", [.. accounts.Select(a => new CheckRow(a.Id.ToString("D"), null, choice.Accounts.Contains(a.Id), a.Label))]));
        filters.Add(FilterItem.Range("from", "to", "mail.col.date", ListChoice.Day(choice.From), ListChoice.Day(choice.To)));
        return new FilterBar("mail.filter", place.Path, [.. filters])
        {
            SearchValue = choice.Search,
            SearchPlaceholderKey = "mail.search",
            Keep = [.. several ? [] : choice.Accounts.Select(a => ("account", a.ToString("D"))), .. choice.Ordering()],
        };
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
               new BulkAction("org.unread", MailActions.Unread, Ic.EyeOff), new BulkAction("org.star", MailActions.Star, Ic.StarLine), new BulkAction("org.unstar", MailActions.Unstar, Ic.Star),
               new BulkAction("org.trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger)];
        if (place.Role == "inbox") actions = [new BulkAction("org.archive", MailActions.Archive, Ic.Archive), .. actions];     // archive takes a mail out of the inbox, so it stands only there
        return new TableSelection<MailRow>(ActAddress + "?next=" + Uri.EscapeDataString(here), "m", static (ref Html h, MailRow r) => h.SetValue(Attr.Value, r.RowId), actions)
        { Choosable = static r => r.RowId != Guid.Empty, Dialog = true };
    }

    /// <summary>
    /// The "⋮" of a row (F2): the same single actions, one form post each, the row's id and the page's address filled in by script (one template for all rows, PERF-04). A row offers only what fits its state ("Gelesen" for an
    /// unread mail, the star on or off), and on a wide table archive, star and trash stand as icons in the row (base's row menu, the owner's rule of 22 December).
    /// </summary>
    public static TableMenu<MailRow> RowMenu(Place place, bool deleteForever)
    {
        static MenuItem Act(string key, string action, string icon, bool danger = false) =>
            MenuItem.Post(key, ActAddress, icon, danger, ("do", action), ("m", TableMenu<MailRow>.IdMark), ("next", TableMenu<MailRow>.HereMark));
        MenuItem[] items = place.Role == "trash"
            ? deleteForever ? [Act("org.restore", MailActions.Restore, Ic.Refresh), MenuItem.Separator(), Act("org.delete_forever", MailActions.DeleteForever, Ic.Trash, danger: true)]
                : [Act("org.restore", MailActions.Restore, Ic.Refresh)]
            : [Act("org.move", MailActions.Move, Ic.Folder), MenuItem.Separator(),
               Act("org.read", MailActions.Read, Ic.Eye).Only("unread"), Act("org.unread", MailActions.Unread, Ic.EyeOff).Not("unread"),
               Act("org.star", MailActions.Star, Ic.StarLine).Not("star").Icon(), Act("org.unstar", MailActions.Unstar, Ic.Star).Only("star").Icon(), MenuItem.Separator(),
               Act("org.trash", MailActions.Trash, Ic.Trash, danger: true).Icon()];
        if (place.Role == "inbox") items = [Act("org.archive", MailActions.Archive, Ic.Archive).Icon(), .. items];
        // a hit of a search that Mail's copy does not hold has no row id: its menu still needs one of its own, because the pager and the live part tell rows apart by it
        return new TableMenu<MailRow>(static r => r.RowId != Guid.Empty ? r.RowId : Stable(r), items)
        {
            Flags = static r => r.Seen ? r.Starred ? "star" : "" : r.Starred ? "unread star" : "unread",
        };
    }

    private static Guid Stable(MailRow r) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(r.AccountId.ToString("N") + r.GmailId + r.FolderId + r.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture))).AsSpan(0, 16));

    // the address the headers add their sort to: this list without its order and page; "newest" tells a later click on the date that it is the first one (ListChoice.Order)
    private static string SortBase(Place place, ListChoice choice)
    {
        var bare = Address(place, choice with { Sort = MailSort.Date, Ascending = false });
        return choice.Sort == MailSort.Date ? bare : bare + (bare.Contains('?') ? "&" : "?") + "newest=1";
    }

    /// <summary>Under "nothing here": an inbox that is connected says that mail comes by itself, every other place what it is for.</summary>
    internal static string EmptyText(Place place, bool synced) => synced && place.Key == "inbox" ? "mail.empty.text" : place.Key + ".empty.text";

    public static IComponent Build(MailListView v)
    {
        var (place, choice, list, deleteForever) = v;
        var accounts = list.Accounts ?? [];
        var several = accounts.Count > 1 && place.Account is null;
        var filtered = choice.Filtered;
        IComponent empty = filtered
            ? new EmptyState(Ic.Search, "mail.none.title", "mail.none.text")
            : new EmptyState(place.Icon, place.Key + ".empty", EmptyText(place, list.Synced));
        var here = Address(place, choice, v.Number);          // every row knows the page it stands on, for the way back
        // the account column only where mails of several accounts can stand: not with one account, nor with a list filtered to one
        var table = new Table<MailRow>(list.Items.Items, Columns(several && choice.Accounts.Count != 1, here, AccountTag.For(accounts), place.Role == "drafts", place.Role is "sent" or "drafts"), place.Key + ".empty")
        {
            LabelKey = "mail.list",
            Explorer = true,
            Key = "mail",
            Sort = new TableSort(choice.Sort, !choice.Ascending, SortBase(place, choice)),
            Head = Filters(place, choice, accounts),
            KeepHeadWhenEmpty = filtered,
            Empty = empty,
            Selection = Selection(place, here, deleteForever),
            RowMenu = RowMenu(place, deleteForever),
        };
        // a search Gmail has not answered in full says which account is missing, so a short or empty list is never silent
        return list.Missing is { } missing ? new Partial(string.Join(", ", missing), here, table) : table;
    }

    /// <summary>
    /// The account of a row as a tag without a dot (base's badge without one) that fits its column (base's <c>fit</c>: a name too long ends in dots inside the whole tag and shows in full in a wider column). The column is narrow,
    /// medium when a name is longer than about eleven letters, and base's wide one (medium on a narrow table) when a name does not fit medium; a long name is also the tag's title. The width is counted in letters, a wide
    /// letter as more than one.
    /// </summary>
    private sealed class AccountTag(ColumnWidth width)
    {
        private const double Narrow = 11, Medium = 20;

        public ColumnWidth Width => width;

        public static AccountTag For(IReadOnlyList<AccountChip> accounts)
        {
            var longest = accounts.Count == 0 ? 0 : accounts.Max(a => Measure(a.Label));
            return new(longest <= Narrow ? ColumnWidth.Narrow : longest <= Medium ? ColumnWidth.Medium : ColumnWidth.Wide);
        }

        private static double Wide(char c) => c is 'i' or 'j' or 'l' or 'I' or '.' or ',' or '\'' or ' ' or ':' or '-' ? 0.6 : c is 'm' or 'w' or 'M' or 'W' or '@' ? 1.6 : char.IsUpper(c) ? 1.25 : 1;

        private static double Measure(string name) => name.Sum(Wide);

        public void Write(ref Html h, MailRow r)
        {
            var name = r.AccountName;
            if (name.Length == 0) return;
            h.Use(Badge.FitCss);          // the style of "fit" stands in a part file of its own
            h.Open(Tag.Span); h.Class("badge"); h.Class("cat-soft"); h.Class("fit");
            if (Measure(name) > Narrow) h.Set(Attr.Title, name);
            h.Text(name);
            h.Close(Tag.Span);
        }
    }

    private sealed class Partial(string accounts, string again, IComponent table) : IComponent
    {
        public void Write(ref Html h)
        {
            Notice.Info(new Said(accounts), new LinkButton(again, "search.again", ButtonKind.Quiet) { IconName = Ic.Refresh }).Write(ref h);
            table.Write(ref h);
        }

        private sealed class Said(string accounts) : IComponent
        {
            public void Write(ref Html h) => h.T("search.partial", "accounts", accounts);
        }
    }
}
