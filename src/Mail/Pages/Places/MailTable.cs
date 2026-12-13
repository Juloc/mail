using Base.Ui;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>What a list of mail needs to be drawn: the place, what the person chose (filter, search) and the answer. The page and its live part draw the same markup from it.</summary>
public sealed record MailListView(Place Place, string Filter, string Search, MailList List);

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
    private static void Open(ref Html h, string cls, bool unread)
    {
        h.Open(Tag.Span); h.Class(cls);
        if (unread) h.Class("mb-unread");
    }

    private static readonly Column<MailRow>[] Columns =
    [
        // the title of a phone row: the dot and the sender, with the date at the line's end (only there; a wide row has its own date column)
        new("mail.col.from", static (ref Html h, MailRow r) =>
        {
            Open(ref h, "mb-line", !r.Seen);
            if (!r.Seen) { h.Open(Tag.Span); h.Class("mb-dot"); h.Set(Attr.AriaHidden, "true"); h.Close(Tag.Span); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.unread"); h.Close(Tag.Span); }
            h.Open(Tag.Span); h.Class("mb-from"); h.Text(r.From); h.Close(Tag.Span);
            h.Open(Tag.Span); h.Class("mb-date-phone"); h.Stamp(r.Date); h.Close(Tag.Span);
            h.Close(Tag.Span);
        }),
        // one line of its own on a phone: the subject, the clip, the snippet
        new("mail.col.subject", static (ref Html h, MailRow r) =>
        {
            Open(ref h, "mb-subj", !r.Seen);
            h.Open(Tag.Span); h.Class("mb-subject");
            if (r.Subject.Length == 0) h.T("mail.nosubject"); else h.Text(r.Subject);
            h.Close(Tag.Span);
            // base v2.0.1-dev.2 has Ic.Paperclip: switch when Mail moves to it
            if (r.HasAttachments) { h.Open(Tag.Span); h.Class("mb-clip"); Icon.Write(ref h, Ic.Link); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.attachments"); h.Close(Tag.Span); h.Close(Tag.Span); }
            if (r.Snippet.Length > 0) { h.Open(Tag.Span); h.Class("mb-snip"); h.Text(" – "); h.Text(r.Snippet); h.Close(Tag.Span); }
            h.Close(Tag.Span);
        }) { OwnLine = true },
        new("mail.col.date", static (ref Html h, MailRow r) => { Open(ref h, "mb-date", !r.Seen); h.Stamp(r.Date); h.Close(Tag.Span); }) { From = ColumnFrom.M, PhoneHide = true, Width = ColumnWidth.Medium },
        // the star only shows now; starring comes with slice F
        new("mail.col.starred", static (ref Html h, MailRow r) =>
        {
            h.Open(Tag.Span); h.Class("mb-star"); if (r.Starred) h.Class("on");
            if (r.Starred) { Icon.Write(ref h, Ic.Star); h.Open(Tag.Span); h.Class("sr-only"); h.T("mail.starred"); h.Close(Tag.Span); }
            h.Close(Tag.Span);
        }) { From = ColumnFrom.M, PhoneHide = true, Width = ColumnWidth.Narrow },
    ];

    /// <summary>The address of the list with the filter, the search and a cursor kept; an empty value is left out.</summary>
    public static string Address(Place place, string filter, string search, string? after = null)
    {
        var parts = new List<string>(3);
        if (filter != "all") parts.Add("filter=" + filter);
        if (search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(search));
        if (after is not null) parts.Add("after=" + Uri.EscapeDataString(after));
        return place.Path + (parts.Count == 0 ? "" : "?" + string.Join('&', parts));
    }

    /// <summary>The address of the live part for this view (what the region asks again when new mail came); the same place, filter, search and cursor.</summary>
    public static string PartAddress(Place place, string filter, string search, string? after)
    {
        var parts = new List<string> { "place=" + place.Role };
        if (filter != "all") parts.Add("filter=" + filter);
        if (search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(search));
        if (after is not null) parts.Add("after=" + Uri.EscapeDataString(after));
        return "/mail/list?" + string.Join('&', parts);
    }

    public static IComponent Build(MailListView v, string? after)
    {
        var (place, filter, search, list) = v;
        var filtered = filter != "all" || search.Length > 0;
        IComponent empty = filtered
            ? new EmptyState(Ic.Search, "mail.none.title", "mail.none.text")
            : list.Synced ? new EmptyState(place.Icon, place.Key + ".empty", "mail.empty.text") : new EmptyState(place.Icon, place.Key + ".empty", place.Key + ".empty.text");
        List<(string, string)> keep = filter == "all" ? [] : [("filter", filter)];
        var bar = new El(Tag.Div,
            new Toolbar("mail.search", place.Path) { SearchValue = search, SearchPlaceholderKey = "mail.search", Keep = keep },
            new Chips("mail.filter", [.. MailQuery.Filters.Select(f => new Chip(Address(place, f, search), "mail.filter." + f, On: f == filter))])).Class("table-bar-head");
        var foot = new El(Tag.Div, new Pager(list.Items.Next is { } next ? Address(place, filter, search, next) : null)).Class("table-foot-row");
        return new Table<MailRow>(list.Items.Items, Columns, place.Key + ".empty")
        {
            LabelKey = "mail.list",
            Explorer = true,
            Key = "mail",
            Head = bar,
            KeepHeadWhenEmpty = filtered,
            Foot = foot,
            Empty = empty,
        };
    }
}
