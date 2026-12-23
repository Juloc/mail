using Base.Core;
using Base.Service;
using Base.Ui;
using Mail.Places;

namespace Mail.Tidy;

/// <summary>
/// The page of the hourly sorting into labels (S2), reached from "Aufräumen" while it holds something: what the AI sorted from the inbox into the person's labels. The open proposals stand grouped by label, each with a box ticked by default; "Verschieben" moves the ticked ones, "Verwerfen" drops them.
/// Below, the mails the AI moved by itself in the last seven days, each with "Rückgängig". Plain forms with the token and the origin (SEC-04), so it works without script. One service call to show it (PERF-01), one to act.
/// </summary>
[Page("/tidy/labels", "mail.write", MaxBody = 16384)]
public sealed class TidyLabelsPage(ReadTidy read, ApplyTidyPicks apply, UndoTidy undo) : Page
{
    private const string FormId = "tidy-form";
    private TidyView _view = new([], []);

    // the subject opens the mail (base's Table writes the link; a mail without a lasting id gets none)
    private static void Open(ref Html h, TidyRow r) { if (Mail.Reading.MailLink.CanOpen(r.GmailId)) h.Set(Attr.Href, Mail.Reading.MailLink.To(r.AccountId, r.GmailId, "/tidy/labels")); }

    private static readonly Column<TidyRow>[] ProposedColumns =
    [
        // the box is inside the sender's label, so the first column (the title of a phone row) is both: a tap on the sender ticks or unticks the mail
        new("tidy.col.from", static (ref Html h, TidyRow r) =>
        {
            h.Open(Tag.Label); h.Class("check"u8);
            h.Open(Tag.Input); h.Set(Attr.Type, "checkbox"); h.Set(Attr.NameOf, "pick"); h.SetValue(Attr.Value, r.Id); h.Flag(Attr.Checked); h.AttrT(Attr.AriaLabel, "table.select_row");
            h.Open(Tag.Span); h.Text(SenderName.Of(r.From)); h.Close(Tag.Span);
            h.Close(Tag.Label);
        }),
        new("tidy.col.subject", static (ref Html h, TidyRow r) => h.Text(r.Subject)) { Link = static (ref Html h, TidyRow r) => Open(ref h, r) },
        new("tidy.col.date", static (ref Html h, TidyRow r) => { if (r.Date is { } d) h.Stamp(d); }) { From = ColumnFrom.M, Width = ColumnWidth.Medium },
    ];

    private static readonly Column<TidyRow>[] MovedColumns =
    [
        new("tidy.col.from", static (ref Html h, TidyRow r) => h.Text(SenderName.Of(r.From))),
        new("tidy.col.subject", static (ref Html h, TidyRow r) => h.Text(r.Subject)) { Link = static (ref Html h, TidyRow r) => Open(ref h, r) },
        new("tidy.col.target", static (ref Html h, TidyRow r) => h.Text(r.TargetName)) { From = ColumnFrom.M, Width = ColumnWidth.Medium },
    ];

    // "Rückgängig" is the row's own action (base RowAction, UI-19): one small form per row that posts the row's id as "undo"; the main action of the row, so it stays beside the row on a phone, where no page of the row offers it
    private static void Undo(ref Html h, TidyRow r) =>
        RowAction.Post(ref h, "/tidy/labels?row=", r.Id, "", "tidy.undo", Ic.Left, RowKind.Main, "undo", r.Id.ToString("D"), "/tidy/labels");

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(read, default);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = result.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (Guid.TryParse(form.Get("undo"), out var undoId))
        {
            var back = await c.Run(undo, undoId);
            return back.Ok ? PageResult.Redirect("/tidy/labels", back.Value.Retry ? "tidy.did_undone_retry" : "tidy.did_undone") : PageResult.Again(back.Error!);
        }
        var ids = form.GetAll("pick").Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        var act = form.Get("act");
        var done = await c.Run(apply, new TidyPick(act, ids));
        if (!done.Ok) return PageResult.Again(done.Error!);
        if (act != TidyPick.Move) return PageResult.Redirect("/tidy/labels", "tidy.did_dismissed", [("count", done.Value.Changed)]);
        // never plain success when some failed or had been moved before (DECISIONS 36)
        var hint = done.Value.Failed > 0 ? "tidy.did_moved_partly" : done.Value.Already > 0 ? "tidy.did_moved_already" : done.Value.Gone > 0 ? "tidy.did_moved_gone" : "tidy.did_moved";
        var there = done.Value.Changed + done.Value.Already;
        return PageResult.Redirect("/tidy/labels", hint, [("count", done.Value.Failed > 0 ? there : done.Value.Changed), ("gone", done.Value.Gone), ("failed", done.Value.Failed), ("already", done.Value.Already)]);
    }

    public override void Define(PageBody page)
    {
        page.Title("tidy.labels_title").Back("/tidy").Place("/tidy");
        if (_view.Proposed.Count == 0 && _view.Moved.Count == 0)
        {
            page.Add(new Card(null, new EmptyState(Ic.Check, "tidy.empty", "tidy.empty_text")));
            return;
        }
        if (_view.Proposed.Count > 0)
        {
            var several = _view.Proposed.Select(r => r.AccountId).Distinct().Count() > 1;
            var groups = _view.Proposed.GroupBy(r => (r.AccountId, r.TargetId))
                .Select(g => new TableGroup<TidyRow>(several ? g.First().AccountName + " › " + g.First().TargetName : g.First().TargetName, g.ToList()) { Head = new Text(several ? g.First().AccountName + " › " + g.First().TargetName : g.First().TargetName), Count = g.Count() })
                .ToList();
            var table = new Table<TidyRow>(new TableGroups<TidyRow>(groups), ProposedColumns, "tidy.empty") { LabelKey = "tidy.proposed" };
            page.Add(new Card("tidy.proposed",
                new Muted("tidy.proposed_text"),
                new Form("/tidy/labels", table,
                    new Button("tidy.move", ButtonKind.Primary) { Name = "act", Value = TidyPick.Move, IconName = Ic.Check },
                    new Button("tidy.dismiss", ButtonKind.Quiet) { Name = "act", Value = TidyPick.Dismiss, IconName = Ic.X }) { Id = FormId }));
        }
        if (_view.Moved.Count > 0)
            page.Add(new Card("tidy.moved", new Muted("tidy.moved_text"), new Table<TidyRow>(_view.Moved, MovedColumns, "tidy.empty") { LabelKey = "tidy.moved", Actions = Undo }));
    }
}
