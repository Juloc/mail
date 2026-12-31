using Base.Core;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;
using Mail.Inbox;
using Shown = Mail.Components.Shown;

namespace Mail.Tidy;

/// <summary>
/// "Aufräumen": the groups of old mail as tiles with a switch, and the floating bar with the total (the approved draft). The same address shows the look-through while it runs, the run while it moves and what it moved
/// (<c>?run=</c>). Without script every key and switch is a form of this page; with it (base's <c>PickBoard.js</c>, <c>SumBar.js</c>) the figures count along and the running ones follow. Switched-off groups are in the address (<c>off=</c>).
/// </summary>
// Five services: whether the AI can work (only while a group waits for it), the groups, the runs (the newest is shown while it goes, and "Verlauf"), the number of rules on the tab, and whether the old sorting into labels still holds something (a line that leads there).
[Page("/tidy", "mail.write", MaxBody = 16384), Budget(Calls = 5, Trips = 8, Kb = 150, Ms = 250)]
public sealed class TidyPage(ReadTidyGroups groups, ReadTidyRuns runs, ReadTidyRules rules, ReadTidy labels, StartTidyLook look, StopTidyLook stopLook, StartTidyRun start, StopTidyRun stopRun, UndoCleanRun undo, ReadAiState aiState) : Page
{
    internal const string PickForm = "tidy-pick";

    private GroupsView _view = new([], LookProgress.Never);
    private IReadOnlyList<RunView> _runs = [];
    private RunView? _run;
    private int _rules, _labels;
    private AiState? _ai;                       // asked only while a group waits for the AI
    private HashSet<string> _off = [];
    private bool _info, _more;

    public override async ValueTask Load(PageContext c)
    {
        _off = TidyWords.Off(c.Query("off"));
        _info = c.Query("never") == "1";
        _more = c.Query("more") == "1";
        var found = await c.Run(groups, default);
        if (!found.Ok) { c.Fail(found.Error!); return; }
        _view = found.Value;
        if (_view.Groups.Any(g => g.AiNeeded))
        {
            var state = await c.Run(aiState, default);
            if (state.Ok) _ai = state.Value;
        }
        var all = await c.Run(runs, default);
        if (all.Ok) _runs = all.Value.Runs;
        var own = _runs.Where(r => r.Rule is null).ToList();
        _run = Guid.TryParse(c.Query("run"), out var id) ? own.FirstOrDefault(r => r.Id == id) : own.FirstOrDefault(r => r.State == RunState.Running || r.Undo == RunState.Running);
        var kept = await c.Run(rules, default);
        if (kept.Ok) _rules = kept.Value.Rules.Count;
        var old = await c.Run(labels, default);
        if (old.Ok) _labels = old.Value.Proposed.Count + old.Value.Moved.Count;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var off = TidyWords.OffText(TidyWords.Off(c.Query("off")));
        var back = TidyWords.Address("/tidy", ("off", off));
        switch (form.Get("do"))
        {
            case "look":
                var started = await c.Run(look, default);
                return started.Ok ? PageResult.Redirect(back) : PageResult.Again(started.Error!);
            case "halt":
                var halted = await c.Run(stopLook, default);
                return halted.Ok ? PageResult.Redirect(back, "tidy.did_halted") : PageResult.Again(halted.Error!);
            case "run":
                // what is ticked is what is taken; a group with its switch off is not sent
                // with the number each tile showed: more than that is shown first, not moved
                var shown = form.GetAll("shown");
                var chosen = form.GetAll("g").Where(g => Groups.All.Contains(g)).Distinct()
                    .Select(g => new CleanChoice(g) { Shown = int.TryParse(shown.FirstOrDefault(v => v.StartsWith(g + ":", StringComparison.Ordinal))?[(g.Length + 1)..], out var n) ? n : null }).ToList();
                var run = await c.Run(start, new CleanInput(chosen));
                if (!run.Ok && run.Error!.Code == "tidy.more_than_shown") return PageResult.Redirect(TidyWords.Address("/tidy", ("off", off), ("more", "1")));
                return run.Ok ? PageResult.Redirect(TidyWords.Address("/tidy", ("run", run.Value.Id.ToString("D")))) : PageResult.Again(run.Error!);
            case "stoprun" when Guid.TryParse(form.Get("run"), out var stop):
                var stopped = await c.Run(stopRun, stop);
                return stopped.Ok ? PageResult.Redirect(TidyWords.Address("/tidy", ("run", stop.ToString("D")))) : PageResult.Again(stopped.Error!);
            case "undo" when Guid.TryParse(form.Get("run"), out var taken):
                var undone = await c.Run(undo, taken);
                return undone.Ok ? PageResult.Redirect(TidyWords.Address("/tidy", ("run", taken.ToString("D")))) : PageResult.Again(undone.Error!);
            default:
                return PageResult.Redirect(back);
        }
    }

    public override void Define(PageBody page)
    {
        page.Title("tidy.title").HeadUnseen();
        page.Add(new TidyHead("proposals", _rules, _runs.Any(r => r.Total > 0), TidyWords.Address("/tidy", ("never", "1"), ("off", TidyWords.OffText(_off)))));
        // named parts: the end of a look-through or a run is put in place without a page load (SumBar.js)
        List<IComponent> notices = [];
        if (_more) notices.Add(Notice.Warn("err.tidy.more_than_shown"));
        if (_labels > 0) notices.Add(new LabelsLine(_labels));
        if (_view.Look.State == LookState.Failed) notices.Add(Notice.Info("tidy.look_failed"));
        if (_ai is { } ai) notices.Add(new TidyAiLine(ai, _view.Look));
        if (_run is { Undo: RunState.Done } back) notices.Add(Notice.Info(back.Lost > 0 ? "tidy.back_partly" : "tidy.back_all"));
        page.Add(new SwapPart("tidy-notices", [.. notices]));
        IComponent[] shown = [new TidyBoard(_view, Shown(), _off), .. _view.Groups.Where(g => g.Count > 0).Select(g => new HiddenField("shown", g.Group + ":" + g.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)))];
        page.Add(new SwapPart("tidy-tiles", new Base.Ui.Form(TidyWords.Address("/tidy", ("off", TidyWords.OffText(_off))), shown) { Id = PickForm, Layout = "" }));
        page.Add(new SwapPart("tidy-bar", new TidyBar(_view, Shown(), _off)));
        if (_info) page.AddDialog(TidyNever.Dialog(TidyWords.Address("/tidy", ("off", TidyWords.OffText(_off)))));
    }

    /// <summary>The run the page shows: one that moves, is taken back, or was asked for by its address and still moved something.</summary>
    private RunView? Shown() => _run is { Undo: not RunState.Done } r ? r : null;

    private sealed class LabelsLine(int count) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.P); h.Class("muted"u8);
            h.Open(Tag.A); h.Set(Attr.Href, "/tidy/labels"); h.Text(TidyWords.Of(ref h, "tidy.labels_line", count)); h.Close(Tag.A);
            h.Close(Tag.P);
        }
    }
}

/// <summary>
/// The one quiet line when a group waits for the AI and it cannot work, with the key that helps: not connected or not allowed (base's <see cref="OutsideMissing"/>), the person's switch off, today's calls used up, or what the last
/// look-through ended with. It always adds that the plain rules work without the AI. Nothing when the AI can work and the last look-through had no such error.
/// </summary>
internal sealed class TidyAiLine(AiState ai, LookProgress look) : IComponent
{
    public void Write(ref Html h)
    {
        if (!ai.Configured)
        {
            if (ai.Way is { } way) new El(Tag.Div, new OutsideMissing(way, AiLink.Name)).Class("cluster").Write(ref h);          // its key as wide as its words
            else new Muted("tidy.ai.not_connected").Write(ref h);
        }
        else if (!ai.Enabled) new El(Tag.Div, new Muted("tidy.ai.off"), new LinkButton(AiCard.Address, "tidy.ai.switch_on", ButtonKind.Neutral) { Size = ButtonSize.Small }).Class("cluster").Write(ref h);
        else if (ai.UsedToday >= ai.Limit) new Muted("tidy.ai.limit").Write(ref h);
        else if (Reason(look.Error) is { } key) new Muted(key).Write(ref h);
        else return;
        new Muted("tidy.ai.without").Write(ref h);
    }

    // "off" is left out: it is on by now, or the lines above would have said it
    private static string? Reason(string? error) => error switch
    {
        null or AiCodes.Off => null,
        AiCodes.Limit => "tidy.ai.limit",
        AiCodes.UsedUp => "tidy.ai.used_up",
        AiCodes.Unavailable => "tidy.ai.unavailable",
        _ => "tidy.ai.failed",
    };
}

/// <summary>The eight tiles. While a run is shown, a tile says what was moved from its group and why some could not be.</summary>
internal sealed class TidyBoard(GroupsView view, RunView? run, IReadOnlySet<string> off) : IComponent
{
    public void Write(ref Html h)
    {
        var done = run is not null && run.State != RunState.Running && run.Undo is null;
        var looking = view.Look.State == LookState.Running;
        var tiles = new List<PickTile>(view.Groups.Count);
        foreach (var g in view.Groups)
        {
            var (icon, cat) = TidyWords.Mark(g.Group);
            var name = TidyWords.Name(ref h, g.Group);
            var examples = new List<PickExample>(g.Examples.Count);
            foreach (var m in g.Examples) examples.Add(new PickExample(Shown.Of(Mail.Places.SenderName.Of(m.From)), TidyWords.Colour(m.From), Shown.Of(m.Subject), TidyWords.Day(ref h, m.Date)));
            var moved = run?.Groups.FirstOrDefault(x => x.Group == g.Group);
            var tile = new PickTile(name, icon, cat) { Examples = examples };
            if (done && moved is not null)
            {
                var said = TidyWords.With(ref h, "tidy.tile.moved", ("n", TidyWords.Count(ref h, moved.Moved)), ("into", TidyWords.Into(ref h, g.Target)));
                if (moved.Failed > 0)
                {
                    var why = moved.Reason is { } reason && h.Texts.Has("err." + reason) ? h.Plain("err." + reason) : h.Plain("tidy.why_unknown");
                    said = TidyWords.With(ref h, "tidy.tile.failed", ("moved", said), ("n", TidyWords.Count(ref h, moved.Failed)), ("why", why));
                }
                tile = tile with { Empty = said, EmptyIcon = moved.Failed > 0 ? Ic.Alert : Ic.CheckCircle, Good = moved.Failed == 0 };
            }
            else if (g.Count > 0)
                tile = tile with
                {
                    All = g.Count > examples.Count ? TidyWords.With(ref h, "tidy.tile.all", ("n", TidyWords.Count(ref h, g.Count))) : null,
                    Figure = TidyWords.Count(ref h, g.Count), Count = g.Count, Target = TidyWords.TargetName(ref h, g.Target), TargetIcon = TidyWords.TargetIcon(g.Target.Target),
                    Mark = g.Target.Target == TargetKind.Trash ? "trash" : null,
                    Href = run is null ? TidyWords.Address("/tidy/group/" + g.Group, ("off", TidyWords.OffText([.. off]))) : null,
                    SwitchName = run is null ? "g" : null, SwitchValue = g.Group, On = !off.Contains(g.Group), FormId = TidyPage.PickForm, SwitchLabel = TidyWords.With(ref h, "tidy.tile.switch", ("group", name)),
                };
            else if (view.Look.State == LookState.None)
                tile = tile with { Empty = h.Plain("tidy.tile.ai_needed"), EmptyIcon = Ic.Spark, SubmitName = run is null ? "do" : null, SubmitValue = "look", FormId = TidyPage.PickForm };
            else if (looking && g.AiNeeded)
                tile = tile with { Empty = h.Plain("tidy.tile.searching"), EmptyIcon = Ic.Spark };
            else if (g.AiNeeded)
                tile = tile with { Empty = h.Plain("tidy.tile.ai_needed"), EmptyIcon = Ic.Spark, SubmitName = run is null ? "do" : null, SubmitValue = "look", FormId = TidyPage.PickForm };
            else
                tile = tile with { Empty = h.Plain("tidy.tile.nothing"), EmptyIcon = Ic.Check };
            tiles.Add(tile);
        }
        new PickBoard("tidy.board", tiles) { Fill = true }.Write(ref h);
    }
}

/// <summary>The bar at the bottom: the total (the trash named apart), "KI durchsehen" and "Aufräumen"; while it looks or moves the running figure and "Anhalten"; after a run what was moved and "Rückgängig".</summary>
internal sealed class TidyBar(GroupsView view, RunView? run, IReadOnlySet<string> off) : IComponent
{
    /// <summary>The part the running bar asks.</summary>
    public const string Part = "/tidy/progress";

    public void Write(ref Html h)
    {
        if (run is { } r) { Run(ref h, r); return; }
        if (view.Look.State == LookState.Running) { Looking(ref h, view.Look); return; }
        var on = view.Groups.Where(g => g.Count > 0 && !off.Contains(g.Group)).ToList();
        var total = on.Sum(g => (long)g.Count);
        var nothing = view.Groups.All(g => g.Count == 0);
        var trash = view.Groups.FirstOrDefault(g => g.Count > 0 && g.Target.Target == TargetKind.Trash && !off.Contains(g.Group));
        var lookKey = view.Look.State == LookState.None ? "tidy.bar.look" : "tidy.bar.look_again";
        List<IComponent> parts = [];
        if (nothing && view.Look.State == LookState.None)
        {
            parts.Add(new SumFigure("", h.Plain("tidy.bar.not_looked")));
            parts.Add(new SumKey(lookKey, Ic.Spark, TidyPage.PickForm) { Name = "do", Value = "look", Primary = true });
        }
        else if (nothing && view.Look.Finished is { } when)
        {
            parts.Add(new SumFigure("", TidyWords.With(ref h, "tidy.bar.looked", ("when", TidyWords.When(ref h, when)))));
            parts.Add(new SumKey(lookKey, Ic.Spark, TidyPage.PickForm) { Name = "do", Value = "look", ShortOnPhone = true });
        }
        else
        {
            parts.Add(new SumFigure(TidyWords.Count(ref h, total), live: true) { More = h.Plain("tidy.bar.mails") });
            if (trash is not null)
                parts.Add(new SumLink(TidyWords.Address("/tidy/group/" + trash.Group, ("off", TidyWords.OffText([.. off]))), Ic.Trash,
                    TidyWords.Count(ref h, on.Where(g => g.Target.Target == TargetKind.Trash).Sum(g => (long)g.Count)), h.Plain("tidy.bar.trash"), "trash"));
            parts.Add(new SumKey(lookKey, Ic.Spark, TidyPage.PickForm) { Name = "do", Value = "look", ShortOnPhone = true });
            parts.Add(new SumKey("tidy.bar.run", Ic.CheckAll, TidyPage.PickForm) { Name = "do", Value = "run", Primary = true, NeedsPick = true, Disabled = total == 0 });
        }
        new SumBar("tidy.title", [.. parts]).Write(ref h);
    }

    private static void Looking(ref Html h, LookProgress look)
    {
        var (figure, words) = look.Total > 0
            ? (TidyWords.Count(ref h, look.Done), TidyWords.With(ref h, "tidy.bar.of_sorts", ("n", TidyWords.Count(ref h, look.Total))))
            : ("", h.Plain("tidy.bar.reading"));
        new SumBar("tidy.title", new SumFigure(figure, words), new SumTrack(look.Done, look.Total, "tidy.bar.progress"), new SumKey("tidy.bar.halt", Ic.Pause, TidyPage.PickForm) { Name = "do", Value = "halt" })
            { Follow = Part }.Write(ref h);
    }

    private static void Run(ref Html h, RunView r)
    {
        var id = r.Id.ToString("D");
        if (r.Undo == RunState.Running)
        {
            new SumBar("tidy.title", new SumFigure(TidyWords.Count(ref h, r.Restored), h.Plain("tidy.bar.restoring")), new SumTrack(r.Restored + r.Lost, r.Restored + r.Lost + r.Moved, "tidy.bar.progress"))
                { Follow = TidyWords.Address(Part, ("run", id)) }.Write(ref h);
            return;
        }
        if (r.State == RunState.Running)
        {
            var seen = r.Total - r.Waiting;
            new Base.Ui.Form(TidyWords.Address("/tidy", ("run", id)), new HiddenField("run", id)) { Id = "tidy-run", Layout = "" }.Write(ref h);
            new SumBar("tidy.title", new SumFigure(TidyWords.Count(ref h, seen), TidyWords.With(ref h, "tidy.bar.of_mails", ("n", TidyWords.Count(ref h, r.Total)))), new SumTrack(seen, r.Total, "tidy.bar.progress"),
                new SumKey("tidy.bar.halt", Ic.Pause, "tidy-run") { Name = "do", Value = "stoprun" }) { Follow = TidyWords.Address(Part, ("run", id)) }.Write(ref h);
            return;
        }
        new Base.Ui.Form(TidyWords.Address("/tidy", ("run", id)), new HiddenField("run", id)) { Id = "tidy-run", Layout = "" }.Write(ref h);
        var words = h.Plain(r.State == RunState.Done ? "tidy.bar.done" : "tidy.bar.done_partly");
        List<IComponent> parts = [new SumFigure(TidyWords.Count(ref h, r.Moved), words)];
        if (r.CanUndo) parts.Add(new SumKey("common.undo", Ic.Undo, "tidy-run") { Name = "do", Value = "undo" });
        new SumBar("tidy.title", [.. parts]).Write(ref h);
    }
}

/// <summary>The bar again while something runs: the look-through or the run named by <c>run</c>. When it has ended the bar says where the page goes on.</summary>
[Part("/tidy/progress", "mail.write")]
public sealed class TidyProgressPart(ReadTidyLook look, ReadTidyRun runs) : Part
{
    private LookProgress? _look;
    private RunView? _run;
    private string _id = "";

    public override async ValueTask Load(PageContext c)
    {
        _id = c.Query("run") ?? "";
        if (Guid.TryParse(_id, out var id))
        {
            var found = await c.Run(runs, new RunQuery(id));
            if (!found.Ok) { c.Fail(found.Error!); return; }
            _run = found.Value;
            return;
        }
        var seen = await c.Run(look, default);
        if (!seen.Ok) { c.Fail(seen.Error!); return; }
        _look = seen.Value;
    }

    public override IComponent Define() => new Bar(_look, _run);

    private sealed class Bar(LookProgress? look, RunView? run) : IComponent
    {
        public void Write(ref Html h)
        {
            if (run is { } r)
            {
                var running = r.State == RunState.Running || r.Undo == RunState.Running;
                var seen = r.Undo == RunState.Running ? r.Restored : r.Total - r.Waiting;
                var total = r.Undo == RunState.Running ? r.Restored + r.Lost + r.Moved : r.Total;
                new SumBar("tidy.title", new SumFigure(TidyWords.Count(ref h, seen), r.Undo == RunState.Running ? h.Plain("tidy.bar.restoring") : TidyWords.With(ref h, "tidy.bar.of_mails", ("n", TidyWords.Count(ref h, total)))),
                    new SumTrack(seen, total, "tidy.bar.progress")) { Done = running ? null : TidyWords.Address("/tidy", ("run", r.Id.ToString("D"))) }.Write(ref h);
                return;
            }
            var l = look!;
            var (figure, words) = l.Total > 0
                ? (TidyWords.Count(ref h, l.Done), TidyWords.With(ref h, "tidy.bar.of_sorts", ("n", TidyWords.Count(ref h, l.Total))))
                : ("", h.Plain("tidy.bar.reading"));
            new SumBar("tidy.title", new SumFigure(figure, words), new SumTrack(l.Done, l.Total, "tidy.bar.progress")) { Done = l.State == LookState.Running ? null : "/tidy" }.Write(ref h);
        }
    }
}
