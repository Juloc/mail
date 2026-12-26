using System.Globalization;
using Base.Core;
using Base.Ui;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>
/// The search and the filters of a list of mail as its address says them, so back, reload, the live part and Undo keep them: <c>q</c>, <c>state</c> (once per state), <c>account</c> (once per account),
/// <c>from</c> and <c>to</c> (days). The old <c>filter=</c> of the chips still works. Every value is checked and an unknown one is left out; whether an account is the person's is the list's to answer (it finds nothing else).
/// </summary>
public sealed record ListChoice(string Search, IReadOnlyList<string> States, IReadOnlyList<Guid> Accounts, DateOnly? From, DateOnly? To, string Sort = MailSort.Date, bool Ascending = false)
{
    public static readonly ListChoice None = new("", [], [], null, null);

    /// <summary>The words of the one field "Sortieren" of the bar (<c>order=</c>); it wins over <c>sort</c> and <c>dir</c> of an older address.</summary>
    public const string Newest = "newest", Oldest = "oldest", BySender = "from", BySubject = "subject";

    private const string DayFormat = "yyyy-MM-dd";

    public bool Filtered => Search.Length > 0 || States.Count > 0 || Accounts.Count > 0 || From is not null || To is not null;

    public static ListChoice Read(PageContext c) => Read(c.Query, c.QueryAll);

    /// <summary>The same from the parts of any address, such as the list a mail was opened from.</summary>
    public static ListChoice Read(Func<string, string?> one, Func<string, IEnumerable<string>> all)
    {
        var search = (one("q") ?? "").Trim();
        if (search.Length > MailQuery.MaxSearch) search = search[..MailQuery.MaxSearch];
        string[] asked = [.. all("state"), .. all("filter")];
        var accounts = all("account").Select(a => Guid.TryParse(a, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(MailQuery.MaxAccounts).ToArray();
        var (sort, ascending) = one("order") switch
        {
            Newest => (MailSort.Date, false),
            Oldest => (MailSort.Date, true),
            BySender => (MailSort.From, true),
            BySubject => (MailSort.Subject, true),
            _ => Order(one("sort"), one("dir"), one("newest") == "1"),
        };
        return new ListChoice(search, [.. MailQuery.AllStates.Where(asked.Contains)], accounts, ReadDay(one("from")), ReadDay(one("to")), sort, ascending);
    }

    // base's header link says "asc" at the first click of a column that was not the order. For the date that click means newest first: the address then also says "newest" (MailTable sets it only while another column is the order)
    private static (string, bool) Order(string? asked, string? dir, bool newest)
    {
        var sort = MailSort.All.Contains(asked) ? asked! : MailSort.Date;
        var ascending = sort == MailSort.Date ? dir == "asc" && !newest : dir != "desc";
        return (sort, ascending);
    }

    /// <summary>The word of the field for this order; null for an order only an older address can name (by account, or a word backwards).</summary>
    public string? Word => (Sort, Ascending) switch
    {
        (MailSort.Date, false) => Newest,
        (MailSort.Date, true) => Oldest,
        (MailSort.From, true) => BySender,
        (MailSort.Subject, true) => BySubject,
        _ => null,
    };

    /// <summary>Whether this is the order a list has without a word about it.</summary>
    public bool DefaultOrder => Sort == MailSort.Date && !Ascending;

    // a day of this time only: a year far away would not survive the step to the day after or into another time zone
    private static DateOnly? ReadDay(string? text) =>
        DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is >= 1970 and <= 9000 ? day : null;

    public static string Day(DateOnly? day) => day?.ToString(DayFormat, CultureInfo.InvariantCulture) ?? "";

    /// <summary>The filters as the name and value pairs of the address; the search is not one of them.</summary>
    public IEnumerable<(string Name, string Value)> Pairs()
    {
        foreach (var state in States) yield return ("state", state);
        foreach (var account in Accounts) yield return ("account", account.ToString("D"));
        if (From is not null) yield return ("from", Day(From));
        if (To is not null) yield return ("to", Day(To));
        foreach (var pair in Ordering()) yield return pair;
    }

    /// <summary>The order as the name and value pairs of the address; none for newest first.</summary>
    public IEnumerable<(string Name, string Value)> Ordering() => DefaultOrder ? [] : [("sort", Sort), ("dir", Ascending ? "asc" : "desc")];

    /// <summary>The choice inside a place: a folder of one account has that account, whatever else the address names.</summary>
    public ListChoice In(Place place) => place.Account is null || Accounts.Count == 0 ? this : this with { Accounts = [] };

    /// <summary>The question for one numbered page, of a list and of a search alike.</summary>
    public MailQuery Query(Place place, int page, int size) =>
        new(place.Role, null, size, States, Search, place.Account is { } one ? [one] : Accounts, From, To, Sort: Sort, Ascending: Ascending, Page: page, Threads: Grouped(place));

    /// <summary>Whether the list of this place shows one row per conversation: not for drafts and starred, never for a search.</summary>
    public bool Grouped(Place place) => place.Role is not ("drafts" or "starred") && Search.Length == 0;
}

/// <summary>What the numbered pages of the mail lists share (base's page numbers, LIST-01): the address says <c>page</c>, the rows of a page are the person's choice of the list (a cookie).</summary>
internal static class MailPages
{
    /// <summary>Names the list: the cookie of its size and the card of "Page x of y".</summary>
    public const string Key = "mail";

    /// <summary>The id of the table's rows (set by <c>MailRows.js</c>: base's table gives its body none).</summary>
    public const string RowsId = "mail-rows";

    /// <summary>The page the address names: 1 when it names none, the last for a number too long to read (as base's <see cref="ListPlace.PageOf"/> answers it).</summary>
    public static int Asked(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Max(1, n) : text is { Length: > 0 } && text.All(char.IsAsciiDigit) ? int.MaxValue : 1;

    /// <summary>The rows of a page: <c>size</c> of the address, else what the person chose for the mail lists.</summary>
    public static int Size(PageContext c) => ListPlace.Of(c, Key, 0).Size;          // base reads the address and the cookie; the total does not matter for it
}
