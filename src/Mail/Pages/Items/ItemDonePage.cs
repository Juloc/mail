using Base.Accounts;
using Base.Service;
using Base.Ui;
using Base.Web.Notifications;

namespace Mail.Items;

/// <summary>
/// What the tick of a row and the button of the entry's page post: <c>done=1</c> ticks the entry off, <c>done=0</c> opens it again, and <c>next</c> is the page the person was on, so the list keeps its
/// search and its place. It has no page of its own (a get answers 405). Another person's entry is 404.
/// </summary>
[Page("/items/{id:guid}/done", "items.write", PostOnly = true, MaxBody = 4096)]
public sealed class ItemDonePage(SetItemDone set, Notifier notifier) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        // the Undo of the toast posts to this address with the answer in the query (a hint carries one address); the buttons of the pages post it in the form
        var done = (form.Get("done") is { Length: > 0 } posted ? posted : c.Query("done")) == "1";
        var result = await c.Run(set, new DoneChange(c.RouteGuid("id") ?? Guid.Empty, done));
        // the example of an app telling a person something (SHELL-05, GUIDE "Sending a notification"): after the write has committed, one line with a link back to the list; a plain text of the app's choice
        if (result.Ok && done && c.Caller is { } person) await notifier.SendAsync(person.UserId, new NotificationDraft("item.done", "One entry ticked off", "Well done.", "/", "ok"), c.Ct);
        if (!result.Ok && result.Error!.Code != "item.unchanged") return PageResult.From(result.Error!);
        var next = RequestChecks.LocalOrNull(form.Get("next") is { Length: > 0 } n ? n : c.Query("next")) ?? "/";
        // what happened, in words, with the step back (decision 484): ticking off is undone by opening it again, and the other way round
        var id = c.RouteGuid("id") ?? Guid.Empty;
        string hint;
        if (done) hint = "hint.item_done"; else hint = "hint.item_reopened";
        return PageResult.Redirect(next, hint, action: new HintAction($"/items/{id}/done?done={(done ? "0" : "1")}&next={Uri.EscapeDataString(next)}", "common.undo", Post: true));
    }
}
