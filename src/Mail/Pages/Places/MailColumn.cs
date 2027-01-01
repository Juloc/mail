using System.Globalization;
using Base.Ui;
using Mail.Components;
using Mail.Inbox;
using Mail.Reading;

namespace Mail.Places;

/// <summary>What a list of mail needs to be drawn: the place, what the person chose (search and filters) and the answer. The list page and the reading page draw their left column from it.</summary>
public sealed record MailListView(Place Place, ListChoice Choice, MailList List)
{
    /// <summary>The page shown; 1 for a search.</summary>
    public int Number => List.Number;
}

/// <summary>A place of the menu that lists mail: its role (the key of the place for <see cref="ListMail"/>), its address, its text key and its mark.</summary>
public sealed record Place(string Role, string Path, string Key, string Icon)
{
    public static readonly Place Inbox = new("inbox", "/", "inbox", Ic.Inbox), Drafts = new("drafts", "/drafts", "drafts", Ic.Edit), Sent = new("sent", "/sent", "sent", Ic.Send),
        Starred = new("starred", "/starred", "starred", Ic.Star), Trash = new("trash", "/trash", "trash", Ic.Trash);

    public static readonly Place[] All = [Inbox, Drafts, Sent, Starred, Trash];

    /// <summary>The one account whose folder this is; null: the place holds the mail of every account.</summary>
    public Guid? Account { get; init; }

    /// <summary>The spam folder: its mails look suspicious, so no code key stands on them.</summary>
    public bool Junk { get; init; }

    /// <summary>The name of a folder of one account with the account ("Posteingang · Privat"), in the person's language; null: the text of <see cref="Key"/>.</summary>
    public string? Name { get; init; }

    /// <summary>A folder of one account. An own folder is named by its id behind a slash, which no role is, so a label called "sent" is not the place "sent".</summary>
    public static Place OfBox(Box box, TextSet words) => OfBox(box) with
    {
        Name = (box.IsMain || box.Role == "junk" ? Base.Web.Notifications.PersonTexts.Plain(words, "nav." + box.Role) : Shown.Of(box.Name)) + " · " + Shown.Of(box.AccountName),
    };

    public static Place OfBox(Box box) => All.FirstOrDefault(p => p.Role == box.Role && box.IsMain) is { } known
        ? known with { Path = box.Path, Account = box.AccountId }
        : new Place(MailQuery.Folder(box.FolderId), box.Path, "folder", Ic.Folder) { Account = box.AccountId, Junk = box.Role == "junk" };

    /// <summary>The place of a role; the inbox for anything that is no place (a query is never trusted).</summary>
    public static Place Of(string? role) => All.FirstOrDefault(p => p.Role == role) ?? Inbox;
}

/// <summary>The addresses of a list: the list itself, its live part and where its rows are posted.</summary>
public static class ListAddress
{
    /// <summary>The address the actions of the list post to (F2): the same list again afterwards, so the toast and its Undo stand on the page the person was on.</summary>
    public const string Act = "/mail/act";

    private static string Join(List<string> parts, ListChoice choice, int page)
    {
        if (choice.Search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(choice.Search));
        foreach (var (name, value) in choice.Pairs()) parts.Add(name + "=" + Uri.EscapeDataString(value));
        if (page > 1) parts.Add("page=" + page.ToString(CultureInfo.InvariantCulture));          // always the last part
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }

    /// <summary>The address of the list with the search, the filters and a page kept; an empty value is left out.</summary>
    public static string Of(Place place, ListChoice choice, int page = 1) => place.Path + Join([], choice, page);

    /// <summary>The address of the live part for this view (what the region asks again when new mail came): the same place, search, filters, page and rows of a page.</summary>
    public static string Part(MailListView v, int? size)
    {
        List<string> parts = [v.Place.Account is null ? "place=" + v.Place.Role : "box=" + Uri.EscapeDataString(v.Place.Path)];
        if (size is { } rows && rows != ListPlace.DefaultSize) parts.Add("size=" + rows.ToString(CultureInfo.InvariantCulture));
        return "/mail/list" + Join(parts, v.Choice, v.Number);
    }
}

/// <summary>
/// The left column of the list page and of the reading page, one builder for both so that name, search, filters and first row stand at the same pixels: base's <see cref="FilterBar"/> (search, state, account, days and the
/// arrangement), the mailbox tabs of a phone, the rows as base's <see cref="SplitList"/> in a live region and the numbered pager.
/// </summary>
internal static class MailColumn
{
    /// <summary>The bar above the rows. <paramref name="path"/> is where the form asks and <paramref name="keep"/> what it carries along: on the reading page its own address and the list it came from.</summary>
    public static FilterBar Bar(Place place, ListChoice choice, IReadOnlyList<AccountChip> accounts, string arrangement, string path, IEnumerable<(string Name, string Value)>? keep = null)
    {
        var filters = new List<FilterItem>(4)
        {
            FilterItem.Multi("state", "mail.state", [.. MailQuery.AllStates.Select(s => new CheckRow(s, "mail.filter." + s, choice.States.Contains(s)))]).Sign(Ic.Inbox),
        };
        // the account filter only when the person has more than one; accounts an address names are kept all the same
        var several = accounts.Count > 1 && place.Account is null;
        if (several) filters.Add(FilterItem.Multi("account", "mail.col.account", [.. accounts.Select(a => new CheckRow(a.Id.ToString("D"), null, choice.Accounts.Contains(a.Id), a.Label))]).Sign(Ic.User));
        filters.Add(FilterItem.Range("from", "to", "mail.col.date", ListChoice.Day(choice.From), ListChoice.Day(choice.To)));
        // the one field "Sortieren". An order only an older address names stays in the address and is named "as chosen", so another filter does not change it
        var word = choice.Word;
        Choice[] orders =
        [
            new(ListChoice.Newest, "mail.sort.newest"), new(ListChoice.Oldest, "mail.sort.oldest"),
            new(ListChoice.BySender, place.Role is "sent" or "drafts" ? "mail.sort.to" : "mail.sort.from"), new(ListChoice.BySubject, "mail.sort.subject"),
            .. word is null ? new Choice[] { new("kept", "mail.sort.kept") } : [],
        ];
        filters.Add(FilterItem.Select("order", "mail.sort", orders, word is null ? "kept" : word == ListChoice.Newest ? "" : word, ListChoice.Newest));
        return new FilterBar("mail.filter", path, [.. filters])
        {
            SearchValue = choice.Search,
            SearchPlaceholderKey = "mail.search",
            Keep = [.. keep ?? [], .. several ? [] : choice.Accounts.Select(a => ("account", a.ToString("D"))), .. word is null ? choice.Ordering() : []],
            Views = Switch(arrangement),
            KeyWord = true,
            PhoneOnAsk = true,
            // what the field suggests while typing; the last searches are base's
            SuggestAt = "/mail/suggest?place=" + place.Role,
        };
    }

    /// <summary>The choice of where the reading pane stands: in the bar above the rows, and beside the title of a mail that stands alone.</summary>
    public static ViewSwitch Switch(string arrangement) => new(Arrangement.Param, arrangement,
        new(Arrangement.Right, "mail.pane_right", Ic.PaneRight), new(Arrangement.Below, "mail.pane_below", Ic.PaneBelow), new(Arrangement.Off, "mail.pane_off", Ic.PaneOff)) { AsMenu = true, HideBelow = 1280 };

    /// <summary>
    /// The mailboxes as tabs that set the account filter, only in the inbox of all accounts, only with more than one, and only under 900 px (base's <see cref="OnlyPhone"/>): a computer has them in the side menu.
    /// </summary>
    public static IComponent? Tabs(Place place, ListChoice choice, IReadOnlyList<AccountChip> accounts)
    {
        if (place.Account is not null || place.Role != "inbox" || accounts.Count < 2) return null;
        NavLink[] links =
        [
            new(ListAddress.Of(place, choice with { Accounts = [] }), "mail.tabs_all", choice.Accounts.Count == 0),
            .. accounts.Select(a => new NavLink(ListAddress.Of(place, choice with { Accounts = [a.Id] }), "", choice.Accounts is [var only] && only == a.Id) { Text = Shown.Of(a.Label) }),
        ];
        return new OnlyPhone(new Capsule("nav.accounts", links));
    }

    /// <summary>The group of one page's parts.</summary>
    public sealed class Stack(IReadOnlyList<IComponent> parts) : IComponent
    {
        public void Write(ref Html h)
        {
            foreach (var p in parts) p.Write(ref h);
        }
    }
}

/// <summary>
/// The rows of a list, two lines each: who (sent mail and drafts: whom to) with the time, the clip and the star, then subject and first words. By date they stand under the day's heading (where the list stands alone). A draft
/// opens in the writing window. Subjects, senders and snippets come from outside and are written as text (SEC-05). With <paramref name="gestures"/> (the list page of a person who may change mail) the rows are swiped and chosen;
/// a hit of a search that Mail's copy does not hold has no id of its own and cannot.
/// </summary>
internal sealed class MailListRows(MailListView v, (Guid Account, string Id)? open, bool gestures, RowSteps? steps = null) : IComponent
{
    public const string SelectForm = "sel";

    public void Write(ref Html h)
    {
        var (place, choice, list) = v;
        // a search Gmail has not answered in full says which account is missing, so a short or empty list is never silent
        if (list.Missing is { Count: > 0 } missing)
        {
            h.Open(Tag.P); h.Class("muted"u8); h.Class("small"u8);
            h.T("search.missing", "accounts", string.Join(", ", missing.Select(Shown.Of)));
            h.Text(" · ");
            h.Open(Tag.A); h.Set(Attr.Href, ListAddress.Of(place, choice, v.Number)); h.T("search.again"); h.Close(Tag.A);
            h.Close(Tag.P);
        }
        var rows = list.Items.Items;
        if (rows.Count == 0)
        {
            (choice.Filtered ? new EmptyState(Ic.Search, "mail.none.title", "mail.none.text") : new EmptyState(place.Icon, place.Key + ".empty", EmptyText(place, list.Synced))).Write(ref h);
        }
        else new SplitList(ListAddress.Of(place, choice), "mail.list", Rows(ref h)) { Gestures = gestures ? Gestures(place) : null, Actions = steps is null ? null : Steps(steps) }.Write(ref h);
        new MailRows(v.Number).Write(ref h);
    }

    /// <summary>Under "nothing here": an inbox that is connected says that mail comes by itself, every other place what it is for.</summary>
    private static string EmptyText(Place place, bool synced) => synced && place.Key == "inbox" ? "mail.empty.text" : place.Key + ".empty.text";

    // swiping right archives (in the trash: back to the inbox), left puts into the trash; only steps with an "Undo", and nothing is deleted for good by a swipe
    private static RowGestures Gestures(Place place) => new(SelectForm)
    {
        Right = place.Role == "trash" ? new SwipeAction(MailActions.Restore, "org.restore", SwipeTone.Accent, Ic.Undo)
            : place.Role == "inbox" ? new SwipeAction(MailActions.Archive, "org.archive", SwipeTone.Accent, Ic.Archive) : null,
        Left = place.Role == "trash" ? null : new SwipeAction(MailActions.Trash, "org.trash", SwipeTone.Danger, Ic.Trash),
    };

    // what can be done to one row: four keys on hover, every step in the right click (base's SplitActions); reply and forward are links, which a row's actions cannot be
    private SplitActions Steps(RowSteps s)
    {
        var (place, choice, _) = v;
        var address = ListAddress.Of(place, choice, v.Number);
        var action = ListAddress.Act + "?next=" + Uri.EscapeDataString(address) + "&row=1" + (choice.Grouped(place) ? "&threads=1" : "");
        if (open is { } o) action += "&at=" + Uri.EscapeDataString(MailLink.To(o.Account, o.Id, address)) + "&open=" + Uri.EscapeDataString(o.Account.ToString("D") + ":" + o.Id);
        static SplitAction Step(string value, string key, string icon, Func<SplitRow, bool>? when = null) => new(value, key, icon) { When = r => r.Choosable && when?.Invoke(r) != false };
        static bool Starred(SplitRow r) => r.Marks?.Any(m => m.Icon == Ic.Star) == true;
        var read = Step(MailActions.Read, "org.read", Ic.Eye, r => r.Unread);
        var unread = Step(MailActions.Unread, "org.unread", Ic.EyeOff, r => !r.Unread);
        var star = Step(MailActions.Star, "org.star", Ic.StarLine, r => !Starred(r));
        var unstar = Step(MailActions.Unstar, "org.unstar", Ic.Star, Starred);
        var trash = Step(MailActions.Trash, "org.trash", Ic.Trash) with { Danger = true };
        var move = Step(MailActions.Move, "org.move", Ic.Folder);
        List<SplitAction> all = place.Role switch
        {
            "trash" => [read, unread, star, unstar, Step(MailActions.Restore, "org.restore", Ic.Undo), move],
            "drafts" => [trash],
            "inbox" => [read, unread, star, unstar, Step(MailActions.Archive, "org.archive", Ic.Archive), trash, move],
            _ => [read, unread, star, unstar, trash, move],
        };
        if (place.Role == "trash" && s.DeleteForever) all.Add(Step(MailActions.DeleteForever, "org.delete_forever", Ic.Trash) with { Danger = true });
        return new SplitActions(action, [.. all]) { SwapParts = s.Swap ? [RowSteps.Part] : null };
    }

    private SplitRow[] Rows(ref Html h)
    {
        var (place, choice, list) = v;
        var rows = list.Items.Items;
        var from = ListAddress.Of(place, choice, v.Number);          // every row knows the page it stands on, for the way back
        var zone = h.Context.Zone;
        var now = h.Context.Now;
        var grouped = choice.DefaultOrder;
        var recipients = place.Role is "sent" or "drafts";
        var split = new SplitRow[rows.Count];
        Span<char> when = stackalloc char[Format.BufferSize];
        for (var i = 0; i < split.Length; i++)
        {
            var r = rows[i];
            var day = DayGroup.Key(r.Date, now, zone);
            var written = day == DayGroup.Yesterday ? h.Plain("mail.when_yesterday")
                : new string(when[..(day == DayGroup.Today ? Format.Clock(when, r.Date, zone) : Format.ShortDate(when, r.Date, now, zone, h.Texts.Format))]);
            string name, sender;
            if (recipients)
            {
                var (first, more) = SenderName.Recipients(r.To);
                sender = SenderName.Lines(r.To).FirstOrDefault() ?? "";
                name = first.Length == 0 ? h.Plain("mail.no_recipient")
                    : h.Plain("mail.row_to").Replace("{name}", Shown.Of(first) + (more > 0 ? " +" + more.ToString(CultureInfo.InvariantCulture) : ""), StringComparison.Ordinal);
            }
            else (name, sender) = (Shown.Of(SenderName.Of(r.From)), r.From);
            var title = r.Count >= 2 ? name + " · " + r.Count.ToString(CultureInfo.InvariantCulture) : name;          // the conversation's mails
            var subject = r.Subject.Length == 0 ? h.Plain("mail.nosubject") : Shown.Of(r.Subject);
            var start = Preview.Of(r.Snippet);
            List<SplitMark> marks = [];
            if (r.HasAttachments) marks.Add(new SplitMark(Ic.Paperclip, "mail.attachments"));
            if (r.Starred) marks.Add(new SplitMark(Ic.Star, "mail.starred"));
            var openable = MailLink.CanOpen(r.GmailId);
            var draft = place.Role == "drafts" && openable;
            var id = r.RowId != Guid.Empty ? r.RowId.ToString("D") : r.AccountId.ToString("N") + "-" + (openable ? r.GmailId : r.FolderId + "-" + r.Uid.ToString(CultureInfo.InvariantCulture));
            var href = draft ? "/compose?account=" + r.AccountId.ToString("D") + "&draft=" + Uri.EscapeDataString(r.GmailId) : openable ? MailLink.To(r.AccountId, r.GmailId, from) : from;
            split[i] = new SplitRow(id, href, title, written)
            {
                Lead = new Avatar(recipients ? SenderName.Of(sender) : name) { Cat = SenderColour(sender) },
                Line = start.Length > 0 ? subject + " – " + start : subject,
                Marks = marks,
                Unread = !r.Seen,
                Current = open is { } o && r.AccountId == o.Account && (r.GmailId == o.Id || r.HoldsOpen),
                Choosable = r.RowId != Guid.Empty,
                Group = grouped ? Words.Key(day) : null,
                // not for what the person wrote or what lies in the trash or the spam
                Copy = place.Junk || recipients || place.Role == "trash" ? null : SignInCode.Of(r.Subject, r.Snippet, r.Arrived ?? r.Date, now),
            };
        }
        return split;
    }

    /// <summary>One colour per sender, the same on every visit.</summary>
    public static int SenderColour(string from) => (int)(Shown.Of(Mail.Compose.ComposeChecks.AddressOf(from)).ToLowerInvariant().Aggregate(2166136261u, (x, ch) => (x ^ ch) * 16777619u) % 10);
}

/// <summary>
/// The actions of the rows of a person who may change mail. <paramref name="Swap"/>: the list keeps its place and only itself is swapped; beside an opened mail the page loads again, since the step may take the mail that is open.
/// </summary>
internal sealed record RowSteps(bool DeleteForever, bool Swap)
{
    public const string Part = "maillist";
}

/// <summary>The first words of a mail as a row shows them: without what newsletters pad them with, and no more than the copy holds (the line is cut with dots at its width, PERF-04).</summary>
internal static class Preview
{
    internal const int Length = 200;          // what the copy holds

    private static readonly char[] InvisibleChars = ['\u00AD', '\u034F', '\u200B', '\u200C', '\u200D', '\u2060', '\uFEFF', '\u180E', '\u2007'];
    private static readonly System.Buffers.SearchValues<char> Invisible = System.Buffers.SearchValues.Create(InvisibleChars);

    public static string Of(string snippet)
    {
        if (snippet.AsSpan().IndexOfAny(Invisible) >= 0) snippet = string.Join(' ', string.Concat(snippet.Split(InvisibleChars)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        snippet = Shown.Of(snippet);
        if (snippet.Length <= Length) return snippet;
        var cut = Length;
        if (char.IsHighSurrogate(snippet[cut - 1])) cut--;
        return snippet[..cut] + "…";
    }
}
