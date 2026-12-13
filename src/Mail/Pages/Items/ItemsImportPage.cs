using System.Globalization;
using Base.Core;
using Base.Ui;

namespace Mail.Items;

/// <summary>
/// TEMPLATE: an assistant of three steps (docs/GUIDE.md, "Page templates"), here "make several entries from pasted lines". It works without script: every step is a form the browser sends, and the
/// state travels in the page itself (a hidden field with the pasted text, the choices as check boxes), never in a session. Nothing the browser sends back is trusted: the last step parses the text
/// again and ONE service (<see cref="CreateItems"/>) checks it once more and writes everything in one transaction. 1 paste (<c>step=1</c> is what the form of step 1 sends), 2 review, 3 the summary (a
/// page of its own after the write, <c>?done=N</c>, so a reload does not write twice). To copy: change what step 1 asks, what a row of step 2 shows and the service; keep the shape.
/// </summary>
[Page("/items/import", "items.write", MaxBody = 64 * 1024)]
public sealed class ItemsImportPage(CreateItems create) : Page
{
    private const string Action = "/items/import";

    private int _step = 1;                       // 1 paste, 2 review, 3 done
    private string _text = "";                   // what was pasted (the person's own words)
    private IReadOnlyList<string> _lines = [];   // its lines, for step 2
    private HashSet<int> _kept = [];             // the rows still ticked
    private int _made;

    public override ValueTask Load(PageContext c)
    {
        // the summary: only a number to show, clamped, never used to write anything
        if (int.TryParse(c.Query("done"), NumberStyles.None, CultureInfo.InvariantCulture, out var done)) { _step = 3; _made = Math.Clamp(done, 0, ImportLines.Most); }
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _text = form.Get("lines");
        if (_text.Length > ImportLines.MaxText) _text = _text[..ImportLines.MaxText];       // the body is limited anyway; a longer text is a wrong field below
        _lines = ImportLines.Parse(_text);
        if (form.Get("step") != "2" || form.Get("do") == "back")
        {
            // step 1 sent: the text must make at least one title, and not too many
            if (form.Get("step") == "2") return PageResult.Render();                          // "back": step 1 again, with the text
            var wrong = ImportLines.Check(_lines, "lines");
            if (wrong is not null) return PageResult.From(wrong);
            _step = 2;
            _kept = [.. Enumerable.Range(0, _lines.Count)];
            return PageResult.Render();
        }
        // step 2 sent: the rows that stay ticked; an index that is no row is dropped
        _step = 2;
        _kept = [.. form.GetAll("keep").Select(k => int.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1).Where(i => i >= 0 && i < _lines.Count)];
        var result = await c.Run(create, new NewItems([.. _lines.Where((_, i) => _kept.Contains(i))]));
        return result.Ok ? PageResult.Redirect(Action + "?done=" + result.Value.ToString(CultureInfo.InvariantCulture)) : PageResult.From(result.Error!);
    }

    /// <summary>One line of step 2: a box that is ticked to keep it. The value is the number of the line, so a long title never travels twice.</summary>
    private sealed class KeepRow(int index, string title, bool kept) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.Label); h.Class("check"u8);
            h.Open(Tag.Input); h.Set(Attr.Type, "checkbox"); h.Set(Attr.NameOf, "keep"); h.Set(Attr.Value, index.ToString(CultureInfo.InvariantCulture)); if (kept) h.Flag(Attr.Checked);
            h.Open(Tag.Span); h.Text(title); h.Close(Tag.Span);
            h.Close(Tag.Label);
        }
    }

    private IComponent Paste() =>
        new Card(null, new Form(Action,
            new HiddenField("step", "1"),
            new FormControl("lines", "import.lines", Form, ControlKind.Multiline, maxLength: ImportLines.MaxText, start: _text).Required().Hint("import.lines_hint"),
            new El(Tag.Div, new LinkButton("/", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("common.next", ButtonKind.Primary) { IconName = Ic.Right }).Class("cluster").Class("end")));

    private IComponent Review()
    {
        // a wrong field of this step (nothing ticked) stands above the rows, in words
        IComponent problem = Form.Error("keep") is { } code ? new Notice("danger", new T("form.error." + code)) : new Text("");
        var rows = _lines.Select((l, i) => (IComponent)new KeepRow(i, l, _kept.Contains(i)));
        return new Card(null,
            new Form(Action,
                new HiddenField("step", "2"), new HiddenField("lines", _text),
                new El(Tag.P, new Counted("import.found", _lines.Count)).Class("muted"),
                problem, new El(Tag.Div, [.. rows]).Class("stack").Class("s"),
                new El(Tag.Div, new Button("common.back", ButtonKind.Quiet) { IconName = Ic.Left, Name = "do", Value = "back" }, new Button("import.make", ButtonKind.Primary) { IconName = Ic.Check }).Class("cluster").Class("between")));
    }

    private IComponent Done() =>
        new Card(null, new EmptyState(Ic.CheckCircle, "import.done", null),
            new El(Tag.P, new Counted("import.made", _made)).Class("center"),
            new El(Tag.Div, new LinkButton(Action, "import.more", ButtonKind.Quiet) { IconName = Ic.Plus }, new LinkButton("/", "import.to_list", ButtonKind.Primary) { IconName = Ic.List }).Class("cluster").Class("end"));

    public override void Define(PageBody page)
    {
        page.Title("import.title").Sub("import.sub").Back("/").Layout("narrow stack");
        var key = _step switch { 1 => "paste", 2 => "review", _ => "done" };
        page.Add(new FlowSteps("import.steps", key, new("paste", "import.step.paste"), new("review", "import.step.review"), new("done", "import.step.done")));
        page.Add(_step switch { 1 => Paste(), 2 => Review(), _ => Done() });
    }
}
