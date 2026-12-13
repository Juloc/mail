using System.Globalization;
using Base.Core;
using Base.Ui;
using Base.Web.Files;

namespace Mail.Items;

/// <summary>
/// TEMPLATE: the overview of an app (docs/GUIDE.md, "Page templates"). Numbers first (each leads to the list as it shows them), then, side by side on a wide screen and one under the other on a phone
/// (<c>columns</c>), the last eight weeks as a chart, the latest entries as rows that lead to their page, and a tile that leads to the files. Two reads, both the person's own: <see cref="ReadOverview"/>
/// (one statement) and <see cref="ReadItems"/> with a small limit (the same service as the list: nothing counted twice). To copy: replace the entries by what the app keeps, keep the shape.
/// Nothing here is slow enough for a <see cref="Deferred"/>; a number that is (a sum over a million rows) moves into a <see cref="Part"/> like <see cref="ItemCountsPart"/>.
/// </summary>
[Page("/overview", "items.read")]
public sealed class OverviewPage(ReadOverview read, ReadItems latest) : Page
{
    private const int LatestShown = 6;

    private Overview _overview = new(0, 0, 0, 0, []);
    private IReadOnlyList<ItemRow> _latest = [];

    public override async ValueTask Load(PageContext c)
    {
        var overview = await c.Run(read, default);
        if (!overview.Ok) { c.Fail(overview.Error!); return; }
        _overview = overview.Value;
        // an empty search and no cursor: the newest few, whatever the person's own "open only" setting says (the overview shows everything that happened)
        var items = await c.Run(latest, new ItemsQuery(null, LatestShown, null, false));
        if (!items.Ok) { c.Fail(items.Error!); return; }
        _latest = items.Value.Items.Items;
    }

    private IComponent Numbers() =>
        new Card("overview.numbers", new NumberStrip("overview.numbers",
            new NumberBox(Ic.Clock, _overview.Open, "items.state.open", "/?open=1"),
            new NumberBox(Ic.Check, _overview.Done, "items.state.done"),
            new NumberBox(Ic.Plus, _overview.NewThisWeek, "overview.new_week"),
            new NumberBox(Ic.List, _overview.All, "items.filter.all", "/")));

    /// <summary>Done at the bottom, open above it: the layers are the two states of the entries made in a week. Whole numbers only, so the scale reads 0, 1, 2 and never 1.5.</summary>
    private IComponent Weeks()
    {
        var points = _overview.Weeks.Select(w => new ChartPoint("", [w.Done, w.Open])
        {
            TitleKey = "overview.week_of",
            Day = w.Start,
        }).ToArray();
        return new Chart("overview-weeks", [ChartSeries.Keyed("items.state.done", 1, "ok"), ChartSeries.Keyed("items.state.open", 0)], points) { TitleKey = "overview.weeks", Height = 130 };
    }

    private IComponent Latest()
    {
        if (_latest.Count == 0) return new Card("overview.latest", new EmptyState(Ic.Bookmark, "items.empty"));
        var rows = _latest.Select(i => (IComponent)new ListRow(new Lead(i.Done ? Ic.Check : Ic.Clock, i.Done ? "ok" : null), new Text(i.Title), new Moment(i.CreatedAt),
            new Badge(ItemWords.State(i.Done), ItemWords.BadgeKind(i.Done))) { Href = "/items/" + i.Id });
        return new Card("overview.latest", new RowList(rows) { Variant = ListVariant.Dense }) { Flush = true, Tall = true };
    }

    /// <summary>A link tile to a page of the base: the files of the person (decision 407). The row is the whole link.</summary>
    private static IComponent FilesTile() =>
        new Card("overview.files", new RowList(new ListRow(new Lead(Ic.Folder), new T("nav.files"), new T("overview.files_text"), new Icon(Ic.Right, "chev")) { Href = FilePaths.List })) { Flush = true, Wide = true };

    public override void Define(PageBody page)
    {
        page.Title("overview.title").Sub("overview.sub").Layout("columns");
        // a grid (decision 425): the numbers and the chart in the left column, the latest entries as high as both beside them, the link tile over the whole row
        page.Add(Numbers());
        page.Add(Latest());
        page.Add(Weeks());
        page.Add(FilesTile());
    }
}
