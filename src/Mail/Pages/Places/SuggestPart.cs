using Base.Service;
using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Reading;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>The filters the search field suggests: the typed word begins the filter's name or another usual word for it, in the person's language (text <c>mail.suggest.words.</c> + the filter, split by commas).</summary>
public static class SuggestedFilters
{
    public const string Week = "week";

    public static readonly string[] All = [MailQuery.Unread, MailQuery.Starred, MailQuery.Attachments, Week];

    public static IEnumerable<string> Matching(string typed, Func<string, string> words)
    {
        var start = typed.Trim();
        return start.Length < 2 ? [] : All.Where(f => words("mail.suggest.words." + f).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(w => w.StartsWith(start, StringComparison.CurrentCultureIgnoreCase)));
    }

    public static string IconOf(string filter) => filter switch { MailQuery.Unread => Ic.EyeOff, MailQuery.Starred => Ic.StarLine, MailQuery.Attachments => Ic.Paperclip, _ => Ic.Calendar };

    public static string Href(string filter, string path, DateOnly today) =>
        filter == Week ? path + "?from=" + ListChoice.Day(today.AddDays(-7)) : path + "?state=" + filter;
}

/// <summary>What the search field of a list suggests while typing: filters, people of the person's own mail and the first matching mails (Mail's own copy only). The person's last searches are base's, kept in the browser.</summary>
[Part("/mail/suggest", "mail.read")]
public sealed class SuggestPart(SuggestPeople people, SuggestMails mails, TextCatalog texts) : Part
{
    private const int MostPeople = 4;

    private string _q = "";
    private SearchGroup[] _groups = [];
    private string[] _filters = [];
    private string _path = "/";

    public override async ValueTask Load(PageContext c)
    {
        _q = (c.Query("q") ?? "").Trim();
        if (_q.Length is < 2 or > 100) return;
        var path = Place.Of(c.Query("place")).Path;
        var words = texts.For(c.Caller!.Language, c.Request.Headers.AcceptLanguage);
        List<SearchGroup> groups = [];
        _path = path;
        _filters = [.. SuggestedFilters.Matching(_q, k => Base.Web.Notifications.PersonTexts.Plain(words, k))];

        // a person who may not write mail has no address suggestions: then only the rest stands
        var found = await c.Run(people, _q);
        if (found.Ok && found.Value.Length > 0)
            groups.Add(new SearchGroup("people", "mail.suggest.people", [.. found.Value.Take(MostPeople).Select(p => new SearchHit(p.Name.Length > 0 ? Shown.Of(p.Name) : p.Address, path + "?q=" + Uri.EscapeDataString(p.Address))
                { Sub = p.Name.Length > 0 ? p.Address : null, Icon = Ic.User })]));

        var first = await c.Run(mails, _q);
        if (!first.Ok) { c.Fail(first.Error!); return; }
        if (first.Value.Length > 0)
            groups.Add(new SearchGroup("mails", "mail.suggest.mails", [.. first.Value.Select(m => new SearchHit(m.Subject.Length > 0 ? Shown.Of(m.Subject) : Base.Web.Notifications.PersonTexts.Plain(words, "mail.nosubject"), MailLink.To(m.Account, m.GmailId, path))
                { Sub = Shown.Of(SenderName.Of(m.From)), Icon = Ic.Inbox })]));
        _groups = [.. groups];
    }

    public override IComponent Define() => new Answer(_q, _path, _filters, _groups);

    // the day of "last week" is the person's own, known when the part is written
    private sealed class Answer(string typed, string path, string[] filters, SearchGroup[] found) : IComponent
    {
        public void Write(ref Html h)
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.Context.Now, h.Context.Zone).DateTime);
            IReadOnlyList<SearchGroup> groups = filters.Length == 0 ? found
                : [new SearchGroup("filters", "mail.suggest.filters", [.. filters.Select(f => new SearchHit("", SuggestedFilters.Href(f, path, today)) { TitleKey = "mail.suggest." + f, Icon = SuggestedFilters.IconOf(f) })]), .. found];
            new SearchResults(typed, groups) { Suggest = true }.Write(ref h);
        }
    }
}
