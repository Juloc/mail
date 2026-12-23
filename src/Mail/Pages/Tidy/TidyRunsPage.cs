using Base.Core;
using Base.Ui;

namespace Mail.Tidy;

/// <summary>The runs of the last 30 days (by hand and by rules): how many mails of which groups, and "Rückgängig" for each that can still be taken back.</summary>
[Page("/tidy/runs", "mail.write", MaxBody = 16384), Budget(Calls = 2, Trips = 4, Ms = 150)]
public sealed class TidyRunsPage(ReadTidyRuns runs, ReadTidyRules rules, UndoCleanRun undo) : Page
{
    private IReadOnlyList<RunView> _runs = [];
    private int _rules;
    private bool _info;

    public override async ValueTask Load(PageContext c)
    {
        _info = c.Query("never") == "1";
        var found = await c.Run(runs, default);
        if (!found.Ok) { c.Fail(found.Error!); return; }
        _runs = [.. found.Value.Runs.Where(r => r.Total > 0)];
        var kept = await c.Run(rules, default);
        if (kept.Ok) _rules = kept.Value.Rules.Count;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!Guid.TryParse(form.Get("run"), out var id)) return PageResult.Redirect("/tidy/runs");
        var done = await c.Run(undo, id);
        return done.Ok ? PageResult.Redirect("/tidy/runs", "tidy.did_undo_started") : PageResult.Again(done.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("tidy.title").HeadUnseen();
        page.Add(new TidyHead("runs", _rules, true, "/tidy/runs?never=1"));
        if (_runs.Count == 0) page.Add(new Card(null, new EmptyState(Ic.History, "tidy.runs.empty", "tidy.runs.empty_text")));
        else page.Add(new Card(null, new Rows(_runs)));
        if (_info) page.AddDialog(TidyNever.Dialog("/tidy/runs"));
    }

    private sealed class Rows(IReadOnlyList<RunView> runs) : IComponent
    {
        public void Write(ref Html h)
        {
            var rows = new List<IComponent>(runs.Count);
            foreach (var r in runs)
            {
                var title = TidyWords.With(ref h, r.Rule is null ? "tidy.runs.by_hand" : "tidy.runs.by_rule", ("when", TidyWords.When(ref h, r.Created)), ("mails", TidyWords.Of(ref h, "tidy.count_mails", r.Moved + r.Restored)));
                var parts = new List<string>(r.Groups.Count);
                foreach (var g in r.Groups) if (g.Total > 0) parts.Add(TidyWords.Name(ref h, g.Group) + " " + TidyWords.Count(ref h, g.Total));
                var sub = string.Join(" · ", parts);
                if (r.Undo == RunState.Done) sub = h.Plain(r.Lost > 0 ? "tidy.back_partly" : "tidy.back_all") + " " + sub;
                else if (r.Failed > 0) sub = TidyWords.With(ref h, "tidy.runs.failed", ("n", TidyWords.Count(ref h, r.Failed))) + " " + sub;
                IComponent[] end = r.CanUndo ? [new Base.Ui.Form("/tidy/runs", new HiddenField("run", r.Id.ToString("D")), new Button("common.undo", ButtonKind.Neutral) { IconName = Ic.Undo, Size = ButtonSize.Small }) { Layout = "" }] : [];
                rows.Add(new ListRow(new Lead(r.Rule is null ? Ic.CheckAll : Ic.Repeat), new Text(title), new Text(sub), end));
            }
            new RowList([.. rows]).Write(ref h);
        }
    }
}
