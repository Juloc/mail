using Base.Core;
using Base.Service;
using Base.Ui;

namespace Mail.Items;

/// <summary>
/// What the delete of a row, of the entry's page and of the edit dialog posts (decision 484, P4): the entry goes to the bin at once, with no question, and the toast says "Entry deleted" with Undo for a few seconds. <c>next</c> is the page
/// the person was on (a local address), so the list keeps its search and its place. It has no page of its own (a get answers 405). Another person's entry is 404.
/// </summary>
[Page("/items/{id:guid}/trash", "items.write", PostOnly = true, MaxBody = 4096)]
public sealed class ItemTrashPage(TrashItem trash) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var result = await c.Run(trash, id);
        if (!result.Ok) return PageResult.From(result.Error!);
        // the entry is gone from the page it was on: a next that names it (its own page) is the list
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        if (next.StartsWith("/items/" + id, StringComparison.Ordinal)) next = "/";
        return PageResult.Redirect(next, "hint.item_trashed", action: new HintAction($"/items/{id}/undo", "common.undo", Post: true));
    }
}

/// <summary>The Undo of the toast: the entry comes back out of the bin and the person is on the list. Only their own entry and only within 30 days (<see cref="UndoTrashItem"/>); anything else is 404. No page of its own (a get answers 405).</summary>
[Page("/items/{id:guid}/undo", "items.write", PostOnly = true, MaxBody = 4096)]
public sealed class ItemUndoPage(UndoTrashItem undo) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/", "hint.item_restored") : PageResult.From(result.Error!);
    }
}
