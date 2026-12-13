using Base.Ui;

namespace Mail.Items;

/// <summary>
/// "New entry" as a dialog page (DIALOG-01): title, note and done, sent by the browser itself. Cancel leads back to the list. A wrong input shows the form again with every wrong field named (FORM-02);
/// a good one saves and leads to the list with a hint.
/// </summary>
[Page("/items/new", "items.write")]
public sealed class ItemNewPage(CreateItem create) : Page
{
    // the timeline sends the day and the page to come back to (?due=2026-11-14&return=/timeline...); both are only suggestions: a day that is no date is left out and the way back is a local path or the list
    private string _due = "", _back = "/", _action = "/items/new";

    public override ValueTask Load(PageContext c)
    {
        _back = Base.Service.RequestChecks.LocalOrNull(c.Query("return")) is { Length: <= 300 } ok ? ok : "/";
        _due = DateOnly.TryParseExact(c.Query("due"), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "";
        _action = c.Here;
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        await Load(c);
        var result = await c.Run(create, new NewItem(form.Get("title"), form.Get("note"), form.Get("done") == "1", form.Get("due")));
        return result.Ok ? PageResult.Redirect(_back, "hint.saved") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page) => page.Title("items.new").AddDialog(ItemForm.Dialog("items.new", _action, _back, Form, "items.add", "", "", false, null, _due));
}

/// <summary>The form of an entry, shared by the page of a new one and the page of an existing one.</summary>
internal static class ItemForm
{
    public static DialogCard Dialog(string titleKey, string action, string closeHref, FormState state, string saveKey, string title, string note, bool done, string? deleteHref, string due = "")
    {
        const string id = "dialog-form";
        return new DialogCard(titleKey, closeHref,
            [new Form(action,
                new FormControl("title", "items.col.title", state, maxLength: 200, start: title).Required().Hints("off"),
                new FormControl("note", "items.col.note", state, ControlKind.Multiline, maxLength: 4000, start: note).Hint("items.field.note_hint"),
                new FormControl("due", "items.col.due", state, ControlKind.Date, start: due).Hint("items.field.due_hint"),
                new FormCheck("done", "items.col.done", state, done)) { Id = id }],
            deleteHref is null ? [] : [new Button("common.delete", ButtonKind.Danger) { FormId = id, FormAction = deleteHref, IconName = Ic.Trash }],
            [new LinkButton(closeHref, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button(saveKey, ButtonKind.Primary) { FormId = id, IconName = Ic.Check }]);
    }
}
