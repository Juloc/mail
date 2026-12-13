using System.Globalization;
using Base.Service;
using Base.Ui;

namespace Mail.Items;

/// <summary>
/// The month view template (decision 413): the entries by the day they are due. A <see cref="PeriodStepper"/> chooses the month (the address: <c>?kind=month&amp;day=2026-11-01</c>; a garbage address is this month), the
/// <see cref="MonthGrid"/> shows each day with a few chips and the <see cref="DayList{TRow}"/> beside it (below it on a phone) has the words: a click on a day with entries leads to its place in the list, a click on an empty
/// day starts a new entry for it. ONE read for the month (<see cref="ReadMonthItems"/>), so the page is one trip. Done entries are quiet. Copy this page for any app that has things on days.
/// </summary>
[Page("/timeline", "items.read")]
public sealed class TimelinePage(ReadMonthItems read, Zones zones, TimeProvider clock) : Page
{
    private static readonly PeriodKind[] MonthOnly = [PeriodKind.Month];

    private IReadOnlyList<ItemRow> _items = [];
    private Period _month;
    private DateOnly _today;
    private bool _canWrite;
    private string _here = "/timeline";

    public override async ValueTask Load(PageContext c)
    {
        _canWrite = c.Allows("items.write");
        _here = c.Here;
        _today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zones.For(c.Caller)).DateTime);
        _month = Period.FromQuery(c.Query("kind"), c.Query("day"), _today, PeriodKind.Month, kinds: MonthOnly);
        // a month far outside what a person writes is this month (and keeps the grid inside the calendar's range)
        if (_month.From.Year is < 1900 or > 9000) _month = Period.Of(PeriodKind.Month, _today);
        var result = await c.Run(read, new MonthQuery(_month.From, _month.To));
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _items = result.Value;
    }

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private string AddAddress(DateOnly day) => "/items/new?due=" + Iso(day) + "&return=" + Uri.EscapeDataString(_here);

    public override void Define(PageBody page)
    {
        page.Title("cal.title").Sub("cal.sub");
        var days = new Dictionary<DateOnly, MonthDay>();
        foreach (var group in _items.GroupBy(i => i.Due!.Value))
        {
            var list = group.ToList();
            days[group.Key] = new MonthDay(list.Count, [.. list.Take(3).Select(i => new MonthChip(i.Title, i.Done))], "#day-" + group.Key.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        var bar = new List<IComponent> { new PeriodStepper("/timeline", _month) { Kinds = MonthOnly, LabelKey = "cal.title" } };
        if (_month.From > _today || _month.To < _today) bar.Add(new LinkButton("/timeline", "cal.today", ButtonKind.Quiet) { IconName = Ic.Calendar });
        page.Add(new El(Tag.Div, [.. bar]).Class("cluster"));

        var grid = new MonthGrid("cal.grid", _month, _today, days) { Add = _canWrite ? AddAddress : null };
        IComponent entries = new DayList<ItemRow>(_items, static r => r.Due!.Value, "cal.list", static (ref Html h, ItemRow r) => h.Text(r.Title))
        {
            Today = _today,
            Link = static (ref Html h, ItemRow r) => h.SetUrl(Attr.Href, "/items/", r.Id),
            Sub = static (ref Html h, ItemRow r) => { if (r.Note.Length > 0) h.Text(r.Note); },
            Amount = static (ref Html h, ItemRow r) => Badge.Write(ref h, ItemWords.State(r.Done), ItemWords.BadgeKind(r.Done)),
            Quiet = static r => r.Done,
            Empty = new EmptyState(Ic.Calendar, "cal.empty", "cal.empty_text", _canWrite ? AddAddress(_month.From) : null, "items.new"),
        };
        page.Add(new El(Tag.Div, new El(Tag.Div, new Card(null, grid)).Class("mg-sticky"), entries).Class("mg-split"));
        if (_canWrite) page.Add(new ActionBar(null, null, new LinkButton(AddAddress(_today >= _month.From && _today <= _month.To ? _today : _month.From), "items.new", ButtonKind.Primary) { IconName = Ic.Plus }));
    }
}
