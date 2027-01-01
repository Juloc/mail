using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Mail.Inbox;
using Mail.Organize;

namespace Mail.Places;

/// <summary>Where a post of F2 leads back to: a path of this server only (the list the person was on), else the inbox. A value from outside is never trusted.</summary>
internal static class ReturnTo
{
    public static string Next(string? next) =>
        next is { Length: > 0 and <= 3200 } && next[0] == '/' && !next.StartsWith("//", StringComparison.Ordinal) && !next.Contains('\\') && !next.Any(char.IsControl) ? next : "/";
}

/// <summary>
/// What a list posts for the chosen rows or one row's menu (F2): <c>do</c> is a <see cref="MailActions"/> word, <c>m</c> the ids of the rows (at most 100), <c>next</c> the list to lead back to. The ids are resolved by
/// <see cref="ResolveRows"/> to the person's own mails, then each folder is acted on by its service. After the step the list shows base's toast with "Rückgängig" (<see cref="MailUndoPage"/>). Moving asks which folder
/// (a dialog), deleting for good asks once (a dialog); both work without script as a page of their own. The step itself is one post, so it works without script too (PAGE-01).
/// A list of conversations says so (<c>threads=1</c>): each row then stands for its conversation's mails there, and the numbers said are mails, not rows.
/// Rows of several folders are done folder by folder; when a later one fails, the list says how many were done and that the rest failed, with the Undo of the done ones. Chosen rows that are not there any more are counted and told.
/// The reading page posts the same words for the conversation it shows: <c>account</c> and one <c>id</c> a mail instead of rows, and <c>page</c>, its own address. <see cref="ResolveMails"/> says where the mails lie, and each step takes
/// the ones it concerns (archive those in the inbox, restore and delete those in the trash, a move those that are not in the target yet). Star and unstar lead back to the page, everything else to the list <c>next</c>
/// (also "unread": the page would mark the mails read again).
/// </summary>
[Page("/mail/act", "mail.write", MaxBody = 16384)]
public sealed class MailActPage(ResolveRows resolve, ResolveMails mails, ArchiveMail archive, MoveMail move, TrashMail trash, RestoreMail restore, SetRead read, SetStar star, DeleteForever delete, PreviewDeleteForever going, JoinUndos join, ListFolders folders, OrganizeSwitches switches, Mail.Mailboxes.ListMailboxes mailboxes, ListMail lists) : Page
{
    private enum Ask { None, Folder, Delete, Refused }

    private Ask _ask;
    private string _next = "/", _page = "/";
    private Guid[] _ids = [];                             // the chosen rows of a list
    private bool _threads;                                // each of them stands for its conversation
    private int _goneRows;                                // chosen rows that are not there any more
    private Guid _account;                                // or the conversation of the reading page: its account and its mails
    private string[] _mails = [];
    private int _count, _listed;                          // how many mails the question is about (every copy), and how many mails they are
    private bool _changed;                                // there is more now than the question before this press said
    private IReadOnlyList<FolderRow> _choices = [];

    private bool Conversation => _mails.Length > 0;

    private FailedStep? _refused;                         // why a step cannot be done, as the question over the page says it
    private IReadOnlyList<AccountChip> _named = [];

    // a step that cannot be done says why: over the page (the script asked), as a small question of its own, since base loads the page under it again after a redirect and the words would be lost; else on the list.
    // What is not the person's stays "not found"
    private async ValueTask<PageResult> Refuse(PageContext c, Guid account, Error error)
    {
        var gone = error.Code == NotThere.Code;
        if (error.Kind == ErrorKind.NotFound && !gone) return PageResult.From(error);
        if (!c.Request.Headers.ContainsKey("X-Base-Dialog")) return PageResult.Redirect(gone ? Gone.To(_next, Gone.Mail) : Told(_next, account, error, partly: false));
        var mine = await c.Run(mailboxes, default(None));
        if (mine.Ok) _named = [.. mine.Value.Select(a => new AccountChip(a.Id, a.Label))];
        (_ask, _refused) = (Ask.Refused, new FailedStep(account, error.Code, false));
        return PageResult.Render();
    }

    // a row's "move" or "delete for good" posted by the script is led here, so its question stands as a page; a get only asks, it changes nothing
    public override async ValueTask Load(PageContext c)
    {
        var action = c.Query("do") ?? "";
        if (c.Request.Method != "GET" || action is not (MailActions.Move or MailActions.DeleteForever)) return;
        await HandleAsync(c, action, c.Query, c.QueryAll);
        if (_ask == Ask.None) c.Redirect(_next);
    }

    public override ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var action = form.Get("do") ?? "";
        if (c.Query("row") == "1" && action is MailActions.Move or MailActions.DeleteForever && c.Query("at") is null && !c.Request.Headers.ContainsKey("X-Base-Dialog"))
            return ValueTask.FromResult(PageResult.Redirect(ListAddress.Act + "?do=" + action + "&next=" + Uri.EscapeDataString(ReturnTo.Next(c.Query("next")))
                + (c.Query("threads") == "1" ? "&threads=1" : "") + string.Concat(form.GetAll("m").Select(m => "&m=" + Uri.EscapeDataString(m)))));
        return HandleAsync(c, action, form.Get, form.GetAll);
    }

    private async ValueTask<PageResult> HandleAsync(PageContext c, string action, Func<string, string?> get, Func<string, IEnumerable<string>> getAll)
    {
        _next = ReturnTo.Next(string.IsNullOrEmpty(get("next")) ? c.Query("next") : get("next"));
        if (action is MailActions.DeleteForever or MailActions.DeleteForeverYes && !switches.DeleteForever) return PageResult.From(Organizer.DeleteOff);
        if (Guid.TryParse(get("account"), out _account))
        {
            _page = ReturnTo.Next(get("page"));
            _mails = [.. getAll("id").Where(i => i.Length > 0).Distinct(StringComparer.Ordinal).Take(ConversationMails.Max + 1)];
            if (_mails.Length is 0 or > ConversationMails.Max) return PageResult.From(TooMany);
        }
        else
        {
            _ids = [.. getAll("m").Select(m => Guid.TryParse(m, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(MailSelection.MaxMails + 1)];
            if (_ids.Length is 0 or > MailSelection.MaxMails) return PageResult.From(TooMany);
            _threads = (get("threads") ?? c.Query("threads")) == "1";
        }
        if (action == MailActions.Move) return await AskFolderAsync(c);
        var target = get("target") ?? "";
        var targets = await TargetsAsync(c, action == MailActions.DeleteForever ? MailActions.DeleteForeverYes : action, target);
        // an account or mail that is not the person's stays "not found"; a mailbox that does not answer is said on the list
        if (!targets.Ok) return await Refuse(c, Conversation ? _account : Guid.Empty, targets.Error!);
        // the question says what goes on the server now, every copy of a mail counted; a "yes" that would take more than it said is asked again (C-33)
        var said = int.TryParse(get("n"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        if (action == MailActions.DeleteForever || (action == MailActions.DeleteForeverYes && said is not null))
        {
            var goes = await GoingAsync(c, targets.Value);
            if (!goes.Ok) return await Refuse(c, Conversation ? _account : Guid.Empty, goes.Error!);
            if (action == MailActions.DeleteForever || goes.Value.Going > said)
            {
                (_count, _listed, _changed) = (goes.Value.Going, goes.Value.Listed, action == MailActions.DeleteForeverYes);
                if (_count == 0) return PageResult.From(Organizer.GoneFromTrash);
                _ask = Ask.Delete;
                return PageResult.Render();
            }
        }
        var deleting = action == MailActions.DeleteForeverYes;
        if (targets.Value.Count == 0)
            return await Refuse(c, Conversation ? _account : Guid.Empty, deleting ? Organizer.GoneFromTrash : !Conversation ? NotThere : action switch
            {
                MailActions.Archive => Organizer.MovedOn,
                MailActions.MoveTo => Error.Invalid("organize.same_folder", "The mails are in this folder already."),
                _ => NotThere,
            });

        // one mail of an opened conversation to the trash: the conversation stays open, at the address "page" names (one of its other mails)
        var stays = Conversation && action == MailActions.Trash && _mails.Length == 1 && get("stay") == "1";
        // an opened mail that leaves its place makes room for the next one of the list; asked before the step, while it still stands there
        var leaving = action is MailActions.Archive or MailActions.Trash or MailActions.MoveTo or MailActions.Restore or MailActions.DeleteForeverYes;
        // a row of the list beside an opened mail: "at" is that mail's page and "open" names it
        var at = !Conversation && c.Query("at") is { Length: > 0 } page ? ReturnTo.Next(page) : null;
        var opened = at is not null && c.Query("open")?.Split(':', 2) is [var who, var which] && Guid.TryParse(who, out var account) ? (Account: account, Id: which) : default;
        var itsOwn = at is not null && targets.Value.Any(r => r.Account == opened.Account && r.Id == opened.Id);
        var leaves = !stays && Conversation && leaving;
        var following = leaves ? await FollowingAsync(c, _page, _account, _mails)
            : itsOwn && leaving ? await FollowingAsync(c, at!, opened.Account, [.. targets.Value.Where(r => r.Account == opened.Account).Select(r => r.Id)]) : null;
        var total = Conversation ? targets.Value.Count : targets.Value.Count + _goneRows;
        var undo = new List<Guid>();
        var count = 0;
        var failed = false;
        var labels = false;
        Error? gone = null;
        var stuck = Guid.Empty;
        Error? why = null;
        foreach (var group in targets.Value.GroupBy(r => (r.Account, r.Folder)))
        {
            var done = await ActAsync(c, action, target, group.Key.Account, group.Key.Folder, [.. group.Select(r => r.Id)]);
            if (!done.Ok)
            {
                // none of this folder's mails is there any more: they are counted with the others that are gone
                if (done.Error!.Code == Organizer.MovedOn.Code || done.Error.Code == Organizer.GoneFromTrash.Code) { gone = done.Error; continue; }
                // nothing done yet: the person stays on the list and is told in words, never a page of its own
                if (count == 0) return await Refuse(c, group.Key.Account, done.Error);
                failed = true;               // the folders before this one are done: say so and offer their Undo
                (stuck, why) = (group.Key.Account, done.Error);
                break;
            }
            undo.AddRange(done.Value.Undo.Where(step => step != Guid.Empty));
            count += done.Value.Count;
            failed |= done.Value.Unchecked > 0;
            labels |= done.Value.LabelsTaken;
        }
        if (count == 0 && gone is not null) return await Refuse(c, Conversation ? _account : Guid.Empty, gone);
        // the records of many mails become one a folder, so the link of the hint stays short enough for its cookie
        if (undo.Count > 1 && await c.Run(join, undo) is { Ok: true } joined) undo = [.. joined.Value];

        // every chosen mail is accounted for: what was not done is failed, or not there any more (a row that does not resolve, or a mail the mailbox does not have)
        var missing = failed ? 0 : total - count;
        var word = action == MailActions.MoveTo ? "move" : action == MailActions.DeleteForeverYes ? "delete_forever" : action;
        var hint = failed ? (deleting ? "hint.org.deleted_partly" : "hint.org.partly") : "hint.org." + word + (missing > 0 ? "_gone" : "") + (labels ? "_labels" : "");
        if (count == 1 && (failed || missing == 0)) hint += "_one";          // base's hints have no plural of their own
        (string, int)[] values = missing > 0 ? [("n", count), ("total", total), ("gone", missing)] : [("n", count)];
        // a star stays where the person reads; "unread" leaves the page, which would mark the mails read again
        var next = stays || (Conversation && action is MailActions.Star or MailActions.Unstar) ? _page : following ?? _next;
        // the opened mail marked unread leads to the list, since its page would mark it read again
        if (at is not null && !(itsOwn && (leaving || action == MailActions.Unread))) next = at;
        // "Rückgängig" of a mail that left brings it back and opens it again
        var back = leaves ? _page : next;
        // the page knows exactly where to go on: the next mail, the rest of the conversation or the same list (base would lead back to the mail that just left)
        return PageResult.Onward(why is null ? next : Told(next, stuck, why, partly: true), hint, values, undo.Count == 0 ? null : new HintAction(MailUndoPage.Address(undo, back), "common.undo", Post: true));
    }

    // what deleting these for good would take, asked of the mailbox folder by folder, a hundred at most at a time
    private async ValueTask<Result<(int Going, int Listed)>> GoingAsync(PageContext c, IReadOnlyList<RowRef> targets)
    {
        var (all, listed) = (0, 0);
        foreach (var group in targets.GroupBy(r => (r.Account, r.Folder)))
            foreach (var ids in group.Select(r => r.Id).Distinct(StringComparer.Ordinal).Chunk(MailSelection.MaxMails))
            {
                var said = await c.Run(going, new MailSelection(group.Key.Account, group.Key.Folder, ids));
                if (!said.Ok && said.Error!.Code != "mail.not_found") return said.Error!;          // none of these is there any more: nothing of them goes
                if (said.Ok) (all, listed) = (all + said.Value.Going, listed + said.Value.Listed);
            }
        return (all, listed);
    }

    /// <summary>
    /// The mail to open when the opened one leaves: the one below it in the list it was opened from (with its filter, order, page or search), at the end the one above; null: none is left, or the mail was not opened from a list.
    /// </summary>
    private async ValueTask<string?> FollowingAsync(PageContext c, string page, Guid account, IReadOnlyList<string> going)
    {
        var path = _next.Split('?')[0];
        var segments = page.Split('?')[0].Split('/');
        if (segments is not ["", "mail", _, var opened] || (Place.All.All(p => p.Path != path) && BoxMenu.Find(c.Caller!.UserId, path) is null)) return null;
        opened = Uri.UnescapeDataString(opened);
        var beside = Mail.Reading.Beside.Of(c.Caller!.UserId, _next, account, opened) with { Size = MailPages.Size(c), Locate = true };

        var read = await c.Run(lists, beside.Query);
        if (!read.Ok) return null;
        var around = new Neighbours(c, lists, beside, read.Value, account, opened, going);
        var found = await around.NextAsync() ?? await around.PreviousAsync();
        return found?.Address(beside);
    }

    /// <summary>The list again, told that a step did not work (the list draws the words, <see cref="FailedStep"/>).</summary>
    private static string Told(string next, Guid account, Error error, bool partly) =>
        next + (next.Contains('?') ? "&" : "?") + "failed=" + account.ToString("D") + "&why=" + Uri.EscapeDataString(error.Code) + (partly ? "&part=1" : "");

    private static Error NotThere => Error.NotFound("mail.not_found", "These mails are not there (any more).");

    private static Error TooMany => Error.Invalid("organize.rows", "Choose between 1 and 100 mails.");

    private sealed record Acted(int Count, IReadOnlyList<Guid> Undo, int Unchecked = 0, bool LabelsTaken = false);

    /// <summary>The mails a step is about, each with the folder to take it from. For the rows of a list that is what was chosen; for a conversation the step says which of the shown mails it concerns.</summary>
    private async ValueTask<Result<IReadOnlyList<RowRef>>> TargetsAsync(PageContext c, string action, string target)
    {
        if (!Conversation)
        {
            var rows = await c.Run(resolve, new RowChoice(_ids, _threads));
            if (!rows.Ok) return rows.Error!;
            _goneRows = rows.Value.Gone;
            return rows.Value.Mails.ToList();
        }
        var placed = await c.Run(mails, new ConversationMails(_account, _mails));
        if (!placed.Ok) return placed.Error!;
        Func<PlacedMail, string?> from = action switch
        {
            MailActions.Archive => static m => m.Inbox,
            MailActions.Restore or MailActions.DeleteForeverYes => static m => m.Trash,
            MailActions.Trash => static m => m.InTrash ? null : m.Best,
            MailActions.Move or MailActions.MoveTo => m => m.MoveFrom(target),
            _ => static m => m.Best ?? m.Trash,          // read and star: the mark is the mail's own, wherever it is
        };
        IEnumerable<PlacedMail> about = placed.Value;
        // the person's own answers stay in Sent when the conversation moves: a move out of Sent would only add the label there and take the mail off Mail's list of sent mail. A conversation of sent mail alone moves as asked
        if ((action is MailActions.Move or MailActions.MoveTo) && placed.Value.Any(m => !m.OnlySent)) about = about.Where(m => !m.OnlySent);
        return about.Select(m => (m.Id, Folder: from(m))).Where(m => m.Folder is not null).Select(m => new RowRef(_account, m.Folder!, m.Id, Guid.Empty)).ToList();
    }

    // one step on the mails of one folder, a hundred at most at a time
    private async ValueTask<Result<Acted>> ActAsync(PageContext c, string action, string target, Guid account, string folder, string[] ids)
    {
        if (ids.Length > MailSelection.MaxMails)
        {
            var first = await ActAsync(c, action, target, account, folder, ids[..MailSelection.MaxMails]);
            if (!first.Ok) return first.Error!.Code == Organizer.MovedOn.Code || first.Error.Code == Organizer.GoneFromTrash.Code
                ? await ActAsync(c, action, target, account, folder, ids[MailSelection.MaxMails..]) : first;
            var rest = await ActAsync(c, action, target, account, folder, ids[MailSelection.MaxMails..]);
            // what the first hundred did stays done and keeps its Undo; the rest that failed is said as "not all"
            return rest.Ok
                ? new Acted(first.Value.Count + rest.Value.Count, [.. first.Value.Undo, .. rest.Value.Undo], first.Value.Unchecked + rest.Value.Unchecked, first.Value.LabelsTaken || rest.Value.LabelsTaken)
                : rest.Error!.Code == Organizer.MovedOn.Code || rest.Error.Code == Organizer.GoneFromTrash.Code ? first : first.Value with { Unchecked = first.Value.Unchecked + ids.Length - MailSelection.MaxMails };
        }
        if (action == MailActions.DeleteForeverYes)
        {
            var deleted = await c.Run(delete, new MailSelection(account, folder, ids));
            return deleted.Ok ? new Acted(deleted.Value.Count, []) : deleted.Error!;
        }
        Result<Organized> done;
        switch (action)
        {
            case MailActions.Archive: done = await c.Run(archive, new MailSelection(account, folder, ids)); break;
            case MailActions.Trash: done = await c.Run(trash, new MailSelection(account, folder, ids)); break;
            case MailActions.Restore: done = await c.Run(restore, new MailSelection(account, folder, ids)); break;
            case MailActions.Read: done = await c.Run(read, new ReadChange(account, folder, ids, true)); break;
            case MailActions.Unread: done = await c.Run(read, new ReadChange(account, folder, ids, false)); break;
            case MailActions.Star: done = await c.Run(star, new StarChange(account, folder, ids, true)); break;
            case MailActions.Unstar: done = await c.Run(star, new StarChange(account, folder, ids, false)); break;
            case MailActions.MoveTo: done = await c.Run(move, new MoveSelection(account, folder, ids, target)); break;
            default: return Error.Invalid("organize.action", "Unknown action.");
        }
        return done.Ok ? new Acted(done.Value.Count, [done.Value.Id], done.Value.Unchecked, done.Value.LabelsTaken) : done.Error!;
    }

    // the folders the person may move into: those of the account of the chosen mails (one account only), in the order of the folder list
    private async ValueTask<PageResult> AskFolderAsync(PageContext c)
    {
        var rows = await TargetsAsync(c, MailActions.Move, "");
        if (!rows.Ok) return await Refuse(c, Guid.Empty, rows.Error!);
        if (rows.Value.Count == 0) return await Refuse(c, Guid.Empty, NotThere);
        var accounts = rows.Value.Select(r => r.Account).Distinct().ToArray();
        if (accounts.Length != 1) return await Refuse(c, Guid.Empty, Error.Invalid("organize.one_account", "Choose mails of one account to move them."));
        var all = await c.Run(folders, new FolderQuery(accounts[0]));
        if (!all.Ok) return await Refuse(c, accounts[0], all.Error!);
        var here = rows.Value.Select(r => r.Folder).Distinct().ToArray();
        _choices = [.. all.Value.Where(f => f.Role is "inbox" or "trash" or "junk" or "label" or "archive" && !(here.Length == 1 && f.Id == here[0]))
            // the first one is chosen when the question opens: never the trash or the spam folder by mistake, they stand last (OrderBy keeps the order of the folder list otherwise)
            .OrderBy(static f => f.Role switch { "trash" => 2, "junk" => 1, _ => 0 })];
        _ask = Ask.Folder;
        return PageResult.Render();
    }

    public override void Define(PageBody page)
    {
        if (_ask == Ask.None) return;
        var cancel = Conversation ? _page : _next;
        if (_refused is { } why)
        {
            page.Title("org.refused_title").AddDialog(new DialogCard("org.refused_title", cancel, [why.Notice(_named)], [], [new LinkButton(cancel, "common.close", ButtonKind.Primary)], 's'));
            return;
        }
        var hidden = new List<IComponent> { new HiddenField("next", _next) };
        if (Conversation) hidden.AddRange([new HiddenField("page", _page), new HiddenField("account", _account.ToString("D")), .. _mails.Select(id => new HiddenField("id", id))]);
        else hidden.AddRange(_ids.Select(id => (IComponent)new HiddenField("m", id.ToString("D"))));
        if (_threads) hidden.Add(new HiddenField("threads", "1"));
        if (_ask == Ask.Delete)
        {
            var number = _count.ToString(CultureInfo.InvariantCulture);
            hidden.InsertRange(0, [new HiddenField("do", MailActions.DeleteForeverYes), new HiddenField("n", number)]);
            List<IComponent> words = [];
            if (_changed) words.Add(Notice.Warn("org.delete_changed"));
            // a mail that lies there more than once: said in words, since the list shows it as the same mail
            if (_count > _listed)
                words.Add(new Muted(_listed == 1 ? new Say("org.delete_copies_one", ("n", number)) : new Say("org.delete_copies", ("mails", _listed.ToString(CultureInfo.InvariantCulture)), ("n", number))));
            words.Add(new Muted("org.delete_text"));
            page.Title("org.delete_forever").AddDialog(new ConfirmDialog(_count == 1 ? "org.delete_title_one" : "org.delete_title", [.. words], "org.delete_do", ListAddress.Act, cancel) { Fields = [.. hidden], TitleValues = [("n", number)] });
            return;
        }
        const string id = "move-form";
        hidden.Insert(0, new HiddenField("do", MailActions.MoveTo));
        hidden.Add(new FormSelect("target", "org.move_field", Form, [.. _choices.Select(f => f.Role is "inbox" or "trash" or "archive" ? new Choice(f.Id, "nav." + f.Role) : new Choice(f.Id, "org.move_field", Text: f.Name))], _choices.Count > 0 ? _choices[0].Id : "") { Search = _choices.Count >= 8 });          // a long list is searched by typing
        page.Title("org.move_title").AddDialog(new DialogCard("org.move_title", cancel,
            [new Muted("org.move_text"), new Form(ListAddress.Act, [.. hidden]) { Id = id, Layout = "stack" }],
            [],
            [new LinkButton(cancel, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("org.move_do", ButtonKind.Primary) { FormId = id, IconName = Ic.Folder }], 's'));
    }
}

/// <summary>
/// The "Rückgängig" of the toast after a step of F2: takes back each step it names (<c>u</c>, ids separated by commas, at most 20) with <see cref="UndoOrganize"/>, then leads back to the list. Only the person's own steps,
/// and a step only once (again when the mailbox stopped answering); anything else is 404. When not every mail could be taken back it says how many were. No page of its own (a get answers 405).
/// </summary>
[Page("/mail/undo", "mail.write", PostOnly = true, MaxBody = 4096)]
public sealed class MailUndoPage(UndoOrganize undo) : Page
{
    public static string Address(IEnumerable<Guid> ids, string next)
    {
        var steps = "/mail/undo?u=" + string.Join(',', ids.Select(i => i.ToString("D"))) + "&next=";
        var address = steps + Uri.EscapeDataString(next);
        // base's toast keeps its link in a cookie of 400 characters: a long way back loses its page first, then the search and the filters; the list itself is kept
        if (address.Length <= 300) return address;
        var at = next.IndexOf("page=", StringComparison.Ordinal);
        var firstPage = at > 0 ? steps + Uri.EscapeDataString(next[..(at - 1)]) : address;          // the page is the last part of a list's address
        return firstPage.Length <= 300 ? firstPage : steps + Uri.EscapeDataString(next.Split('?')[0]);
    }

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var steps = (c.Query("u") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(20).ToArray();
        if (steps.Length == 0) return PageResult.From(Error.NotFound("organize.undo_none", "There is nothing to take back (any more)."));
        var back = 0;
        var partly = false;
        var again = new List<Guid>();
        Error? first = null;
        var any = false;
        foreach (var step in steps)
        {
            var done = await c.Run(undo, step);
            if (!done.Ok) { first ??= done.Error; continue; }
            any = true;
            back += done.Value.Count;
            partly |= done.Value.Count < done.Value.Total;
            if (done.Value.Retry) again.Add(step);
        }
        // a second "Rückgängig" of the same step is an everyday thing and said in words
        if (!any) return first!.Code == "organize.undo_none" ? PageResult.Onward(ReturnTo.Next(c.Query("next")), "hint.org.undo_none") : PageResult.From(first);
        var next = ReturnTo.Next(c.Query("next"));
        // never plain success when something could not be taken back; what can be tried again is offered again
        if (again.Count > 0) return PageResult.Onward(next, back == 1 ? "hint.org.undone_retry_one" : "hint.org.undone_retry", [("n", back)], new HintAction(Address(again, next), "common.undo", Post: true));
        return partly || first is not null ? PageResult.Onward(next, back == 1 ? "hint.org.undone_partly_one" : "hint.org.undone_partly", [("n", back)]) : PageResult.Onward(next, "hint.org.undone");
    }
}
