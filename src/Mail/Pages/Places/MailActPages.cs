using Base.Core;
using Base.Ui;
using Mail.Inbox;
using Mail.Organize;

namespace Mail.Places;

/// <summary>Where a post of F2 leads back to: a path of this server only (the list the person was on), else the inbox. A value from outside is never trusted.</summary>
internal static class ReturnTo
{
    public static string Next(string? next) =>
        next is { Length: > 0 and <= 400 } && next[0] == '/' && !next.StartsWith("//", StringComparison.Ordinal) && !next.Contains('\\') && !next.Any(char.IsControl) ? next : "/";
}

/// <summary>
/// What a list posts for the chosen rows or one row's menu (F2): <c>do</c> is a <see cref="MailActions"/> word, <c>m</c> the ids of the rows (at most 100), <c>next</c> the list to lead back to. The ids are resolved by
/// <see cref="ResolveRows"/> to the person's own mails, then each folder is acted on by its service. After the step the list shows base's toast with "Rückgängig" (<see cref="MailUndoPage"/>). Moving asks which folder
/// (a dialog), deleting for good asks once (a dialog); both work without script as a page of their own. The step itself is one post, so it works without script too (PAGE-01).
/// Rows of several folders are done folder by folder; when a later one fails, the list says how many were done and that the rest failed, with the Undo of the done ones.
/// </summary>
[Page("/mail/act", "mail.write", PostOnly = true, MaxBody = 16384)]
public sealed class MailActPage(ResolveRows resolve, ArchiveMail archive, MoveMail move, TrashMail trash, RestoreMail restore, SetRead read, SetStar star, DeleteForever delete, ListFolders folders) : Page
{
    private enum Ask { None, Folder, Delete }

    private Ask _ask;
    private string _next = "/";
    private Guid[] _ids = [];
    private IReadOnlyList<FolderRow> _choices = [];

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _next = ReturnTo.Next(string.IsNullOrEmpty(form.Get("next")) ? c.Query("next") : form.Get("next"));
        _ids = [.. form.GetAll("m").Select(m => Guid.TryParse(m, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(MailSelection.MaxMails + 1)];
        if (_ids.Length is 0 or > MailSelection.MaxMails) return PageResult.From(Error.Invalid("organize.rows", "Choose between 1 and 100 mails."));
        var action = form.Get("do");
        if (action == MailActions.Move) return await AskFolderAsync(c);
        if (action == MailActions.DeleteForever) { _ask = Ask.Delete; return PageResult.Render(); }
        var rows = await c.Run(resolve, _ids);
        if (!rows.Ok) return PageResult.From(rows.Error!);
        if (rows.Value.Count == 0) return PageResult.From(Error.NotFound("mail.not_found", "Some of these mails are not there (any more)."));

        var undo = new List<Guid>();
        var count = 0;
        var failed = false;
        foreach (var group in rows.Value.GroupBy(r => (r.Account, r.Folder)))
        {
            var done = await ActAsync(c, form, action, group.Key.Account, group.Key.Folder, [.. group.Select(r => r.Uid)]);
            if (!done.Ok)
            {
                if (count == 0) return PageResult.From(done.Error!);
                failed = true;               // the folders before this one are done: say so and offer their Undo
                break;
            }
            if (done.Value.Undo is { } step) undo.Add(step);
            count += done.Value.Count;
        }
        var hint = !failed ? "hint.org." + (action == MailActions.MoveTo ? "move" : action == MailActions.DeleteForeverYes ? "delete_forever" : action)
            : action == MailActions.DeleteForeverYes ? "hint.org.deleted_partly" : "hint.org.partly";
        return PageResult.Redirect(_next, hint, [("n", count)], undo.Count == 0 ? null : new HintAction(MailUndoPage.Address(undo, _next), "common.undo", Post: true));
    }

    // one step on the mails of one folder: how many it touched and the id of its Undo (a final delete has none)
    private async ValueTask<Result<(int Count, Guid? Undo)>> ActAsync(PageContext c, FormData form, string action, Guid account, string folder, uint[] uids)
    {
        if (action == MailActions.DeleteForeverYes)
        {
            var gone = await c.Run(delete, new MailSelection(account, folder, uids));
            return gone.Ok ? (gone.Value.Count, null) : gone.Error!;
        }
        Result<Organized> done;
        switch (action)
        {
            case MailActions.Archive: done = await c.Run(archive, new MailSelection(account, folder, uids)); break;
            case MailActions.Trash: done = await c.Run(trash, new MailSelection(account, folder, uids)); break;
            case MailActions.Restore: done = await c.Run(restore, new MailSelection(account, folder, uids)); break;
            case MailActions.Read: done = await c.Run(read, new ReadChange(account, folder, uids, true)); break;
            case MailActions.Unread: done = await c.Run(read, new ReadChange(account, folder, uids, false)); break;
            case MailActions.Star: done = await c.Run(star, new StarChange(account, folder, uids, true)); break;
            case MailActions.Unstar: done = await c.Run(star, new StarChange(account, folder, uids, false)); break;
            case MailActions.MoveTo: done = await c.Run(move, new MoveSelection(account, folder, uids, form.Get("target"))); break;
            default: return Error.Invalid("organize.action", "Unknown action.");
        }
        return done.Ok ? (done.Value.Count, done.Value.Id) : done.Error!;
    }

    // the folders the person may move into: those of the account of the chosen rows (one account only), in the order of the folder list
    private async ValueTask<PageResult> AskFolderAsync(PageContext c)
    {
        var rows = await c.Run(resolve, _ids);
        if (!rows.Ok) return PageResult.From(rows.Error!);
        var accounts = rows.Value.Select(r => r.Account).Distinct().ToArray();
        if (accounts.Length != 1) return PageResult.From(Error.Invalid("organize.one_account", "Choose mails of one account to move them."));
        var all = await c.Run(folders, new FolderQuery(accounts[0]));
        if (!all.Ok) return PageResult.From(all.Error!);
        var here = rows.Value.Select(r => r.Folder).Distinct().ToArray();
        _choices = [.. all.Value.Where(f => f.Role is "inbox" or "trash" or "junk" or "label" or "all" && !(here.Length == 1 && f.Id == here[0]))];
        _ask = Ask.Folder;
        return PageResult.Render();
    }

    public override void Define(PageBody page)
    {
        if (_ask == Ask.None) return;
        var hidden = new List<IComponent> { new HiddenField("next", _next) };
        hidden.AddRange(_ids.Select(id => (IComponent)new HiddenField("m", id.ToString("D"))));
        if (_ask == Ask.Delete)
        {
            hidden.Insert(0, new HiddenField("do", MailActions.DeleteForeverYes));
            page.Title("org.delete_forever").AddDialog(new ConfirmDialog("org.delete_title", [new Muted("org.delete_text")], "org.delete_do", MailTable.ActAddress, _next) { Fields = [.. hidden], TitleValues = [("n", _ids.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))] });
            return;
        }
        const string id = "move-form";
        hidden.Insert(0, new HiddenField("do", MailActions.MoveTo));
        hidden.Add(new FormSelect("target", "org.move_field", Form, [.. _choices.Select(f => f.Role is "inbox" or "trash" ? new Choice(f.Id, "nav." + f.Role) : new Choice(f.Id, "org.move_field", Text: f.Name))], _choices.Count > 0 ? _choices[0].Id : ""));
        page.Title("org.move_title").AddDialog(new DialogCard("org.move_title", _next,
            [new Muted("org.move_text"), new Form(MailTable.ActAddress, [.. hidden]) { Id = id, Layout = "stack" }],
            [],
            [new LinkButton(_next, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("org.move_do", ButtonKind.Primary) { FormId = id, IconName = Ic.Folder }], 's'));
    }
}

/// <summary>
/// The "Rückgängig" of the toast after a step of F2: takes back each step it names (<c>u</c>, ids separated by commas, at most 20) with <see cref="UndoOrganize"/>, then leads back to the list. Only the person's own steps,
/// and a step only once; anything else is 404. When not every mail could be taken back it says how many were. No page of its own (a get answers 405).
/// </summary>
[Page("/mail/undo", "mail.write", PostOnly = true, MaxBody = 4096)]
public sealed class MailUndoPage(UndoOrganize undo) : Page
{
    public static string Address(IEnumerable<Guid> ids, string next) => "/mail/undo?u=" + string.Join(',', ids.Select(i => i.ToString("D"))) + "&next=" + Uri.EscapeDataString(next);

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var steps = (c.Query("u") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(20).ToArray();
        if (steps.Length == 0) return PageResult.From(Error.NotFound("organize.undo_none", "There is nothing to take back (any more)."));
        var back = 0;
        var partly = false;
        Error? first = null;
        var any = false;
        foreach (var step in steps)
        {
            var done = await c.Run(undo, step);
            if (!done.Ok) { first ??= done.Error; continue; }
            any = true;
            back += done.Value.Count;
            partly |= done.Value.Count < done.Value.Total;
        }
        if (!any) return PageResult.From(first!);
        var next = ReturnTo.Next(c.Query("next"));
        // never plain success when something could not be taken back
        return partly || first is not null ? PageResult.Redirect(next, "hint.org.undone_partly", [("n", back)]) : PageResult.Redirect(next, "hint.org.undone");
    }
}
