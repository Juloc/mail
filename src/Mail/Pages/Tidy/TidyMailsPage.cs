using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Places;
using Mail.Reading;
using Shown = Mail.Components.Shown;

namespace Mail.Tidy;

/// <summary>Where on the mails of a group the person is, as the address says it: a sender, the open mail, the page of the list, what was switched off before, and "none" (every box off, for this look).</summary>
internal sealed record GroupPlace(string Group, string? Sender, bool All, Guid Account, string Id, int Page, string? Off, bool None)
{
    /// <summary>What the bar over the mails chose: the search, the unread ones only and the order (a word of <see cref="GroupOrder"/>).</summary>
    public string Search { get; init; } = "";
    public bool Unread { get; init; }
    public string Order { get; init; } = GroupOrder.Newest;

    private (string, string?)[] Chosen => [("q", Search), ("unread", Unread ? "1" : null), ("order", Order == GroupOrder.Newest ? null : Order)];

    public string Path => "/tidy/group/" + Group;

    public string With(params ReadOnlySpan<(string Name, string? Value)> more)
    {
        List<(string, string?)> query = [("s", Sender), ("v", All ? "1" : null), ("off", Off), ("none", None ? "1" : null), .. Chosen];
        foreach (var m in more) { query.RemoveAll(q => q.Item1 == m.Name); query.Add(m); }
        return TidyWords.Address(Path, [.. query]);
    }

    public string Mail(Guid account, string id) => With(("a", account.ToString("D")), ("id", id), ("page", Page > 1 ? Page.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));

    public string Pane(Guid account, string id) => TidyWords.Address("/tidy/mail", [("group", Group), ("a", account.ToString("D")), ("id", id), ("s", Sender), ("v", All ? "1" : null), ("off", Off), .. Chosen]);

    /// <summary>The address the endless list asks.</summary>
    public string More() => TidyWords.Address("/tidy/mails", [("group", Group), ("s", Sender), ("off", Off), ("none", None ? "1" : null), .. Chosen]);

    /// <summary>The question for the page of mails.</summary>
    public GroupMailQuery Query(int size) => new(Group, Sender, Page, size, Search, Unread, Order);

    /// <summary>What the bar over the mails carries along (everything that is not one of its own fields).</summary>
    public IReadOnlyList<(string Name, string Value)> Carried =>
        [.. new (string Name, string? Value)[] { ("s", Sender), ("v", All ? "1" : null), ("off", Off), ("none", None ? "1" : null) }.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => (p.Name, p.Value!))];

    public static GroupPlace Read(PageContext c, string group)
    {
        var sender = c.Query("s") is { Length: > 0 and <= 320 } s ? s.Trim().ToLowerInvariant() : null;
        var off = TidyWords.OffText(TidyWords.Off(c.Query("off")));
        return new GroupPlace(group, sender, c.Query("v") == "1", Guid.TryParse(c.Query("a"), out var a) ? a : Guid.Empty, ConversationQuery.IsId(c.Query("id")) ? c.Query("id")! : "",
            MailPages.Asked(c.Query("page")), off, c.Query("none") == "1") { Search = GroupMailQuery.Cut(c.Query("q")), Unread = c.Query("unread") == "1", Order = GroupOrder.Of(c.Query("order")) };
    }
}

/// <summary>
/// The exact mails of a group (the approved draft): the senders, their mails (endless), the open mail. A box that is taken away says "no" at once: that sender or mail is never proposed in this group again, and the notice takes it back.
/// Without script every box, key and row is a form or a link of this page; with it the boxes post in the background and the open mail is fetched (base's <c>TickRows.js</c>, <c>TriPane.js</c>).
/// </summary>
// The groups (target and total), the senders, the mails and the rules (the mark "immer ..."), and the mail of the third area (named by the address, else the first listed): it opens the mailbox like the reading page (PERF-02).
[Page("/tidy/group/{group}", "mail.write", MaxBody = 65536), Budget(Calls = 6, Trips = 10, Kb = 400, Ms = 250)]
public sealed class TidyMailsPage(ReadTidyGroups groups, ReadTidySenders senders, ReadTidyMails mails, ReadTidyRules rules, ReadConversation conversation, ReadUnsubscribe preview,
    RefuseTidy refuse, TakeBackTidyRefusal takeBack, ReadTidyKept keptState, SetTidyTarget setTarget, SaveTidyRule saveRule, UnsubscribeSender unsubscribe) : Page
{
    internal const int Size = 50;
    private const string Act = "tidy-act";

    private GroupPlace _place = new("", null, false, Guid.Empty, "", 1, null, false);
    private GroupSummary? _group;
    private SendersView _senders = new([], false);
    private GroupMails _mails = new([], 0, 1);
    private IReadOnlyList<RuleView> _rules = [];
    private Conversation? _conversation;
    private (Guid Account, string Id) _shown;                  // the mail in the third area: the one the address names, else the first listed
    private KeptState _kept = new();                           // only a mail the address names can be kept: the list holds none
    private UnsubscribePreview? _preview;
    private string? _why;
    private Error? _noUnsubscribe;
    private string? _ask, _link;
    private Guid _owner;

    public override async ValueTask Load(PageContext c)
    {
        var group = c.Route("group") ?? "";
        if (!Groups.All.Contains(group)) { c.Fail(Error.NotFound("tidy.group_not_found", "There is no such group.")); return; }
        _place = GroupPlace.Read(c, group);
        _ask = c.Query("ask");
        _owner = c.Caller!.UserId;
        var found = await c.Run(groups, default);
        if (!found.Ok) { c.Fail(found.Error!); return; }
        _group = found.Value.Groups.First(g => g.Group == group);
        if (_ask == "unsubscribe" && _place.Sender is { } s)
        {
            // the question only: it names whom the press reaches
            _why = c.Query("failed") is not null ? "tidy.unsubscribe.failed" : c.Query("changed") is not null ? "tidy.unsubscribe.changed" : null;
            // after a request that failed the mail is offered, else the link: each is a question of its own
            var seen = await c.Run(preview, new UnsubscribeInput(s, c.Query("failed") is not null ? Unsubscribed.Mail : c.Query("way")));
            // the way that was asked for may not be there: then the question is for what there is now
            if (!seen.Ok && seen.Error!.Code == Unsubscriber.Changed.Code) seen = await c.Run(preview, new UnsubscribeInput(s, c.Query("failed") is not null ? Unsubscribed.Link : null));
            if (seen.Ok) _preview = seen.Value; else _noUnsubscribe = seen.Error;
        }
        var who = await c.Run(senders, new GroupQuery(group));
        if (who.Ok) _senders = who.Value;
        var list = await c.Run(mails, _place.Query(Size));
        if (list.Ok) _mails = list.Value;
        var kept = await c.Run(rules, default);
        if (kept.Ok) _rules = kept.Value.Rules;
        // the third area is written with the page, never filled in afterwards: with no mail named it holds the first listed one, which is read only and stays unread. A question over the page needs none.
        _shown = _place.Id.Length > 0 ? (_place.Account, _place.Id) : _ask is null && _mails.Items is [var first, ..] ? (first.AccountId, first.GmailId) : default;
        if (_place.Id.Length > 0)
        {
            var state = await c.Run(keptState, new KeptQuery(group, _place.Account, _place.Id));
            if (state.Ok) _kept = state.Value;
        }
        if (_shown.Id is { Length: > 0 })
        {
            var open = await c.Run(conversation, new ConversationQuery(_shown.Account, _shown.Id, false, false));          // a slow mailbox: ReadConversation's own time limit, then the copy
            if (open.Ok) _conversation = open.Value;
        }
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var group = c.Route("group") ?? "";
        if (!Groups.All.Contains(group)) return PageResult.Fail(Error.NotFound("tidy.group_not_found", "There is no such group."));
        var place = GroupPlace.Read(c, group);
        var here = place.With();

        if (Guid.TryParse(c.Query("undo"), out var refusal))
        {
            var back = await c.Run(takeBack, refusal);
            return back.Ok ? PageResult.Redirect(here, "tidy.did_back") : PageResult.Again(back.Error!);
        }
        // the Undo of "clean it up after all": the "no" is said again
        if (c.Query("no") is { Length: > 0 } undone && Refusal(group, undone) is { } once)
        {
            var no = await c.Run(refuse, once);
            return no.Ok ? PageResult.Redirect(here, once.Sender is null ? "tidy.did_kept_mail" : "tidy.did_kept_sender") : PageResult.Again(no.Error!);
        }
        // the key under a mail that is kept already: the "no" is taken back (saying it first is how its id is found; it is the same "no")
        if (form.Get("keep") is ['b', ':', .. var value] && Refusal(group, value) is { } kept)
        {
            var no = await c.Run(refuse, kept);
            if (!no.Ok) return PageResult.Again(no.Error!);
            var back = await c.Run(takeBack, no.Value.Id);
            return back.Ok ? PageResult.Redirect(here, "tidy.did_back", null, new HintAction(TidyWords.Address(here, ("no", value)), "common.undo", Post: true)) : PageResult.Again(back.Error!);
        }
        if (form.Get("keep") is { Length: > 0 } keep)
        {
            // "all" is for this look only: nothing is remembered, the tiles page gets the group switched off
            if (keep == "all") return PageResult.Redirect((place with { None = form.Get("tick") != "1" }).With());
            if (Refusal(group, keep) is not { } input) return PageResult.Redirect(here);
            var no = await c.Run(refuse, input);
            if (!no.Ok) return PageResult.Again(no.Error!);
            // ticked again: the "no" that was just asked for is the one to take back (saying it twice is the same "no")
            if (form.Get("tick") == "1")
            {
                var back = await c.Run(takeBack, no.Value.Id);
                return back.Ok ? PageResult.Redirect(here) : PageResult.Again(back.Error!);
            }
            return PageResult.Redirect(here, input.Sender is null ? "tidy.did_kept_mail" : "tidy.did_kept_sender", null,
                new HintAction(TidyWords.Address(here, ("undo", no.Value.Id.ToString("D"))), "common.undo", Post: true));
        }
        if (form.Get("to") is { Length: > 0 } to)
        {
            if (to == TargetKind.Folder && form.Get("folder").Length == 0) return PageResult.Redirect(place.With(("ask", "folder")));
            var set = await c.Run(setTarget, new SetTargetInput(group, to, to == TargetKind.Folder ? form.Get("folder") : null));
            return set.Ok ? PageResult.Redirect(here) : PageResult.Again(set.Error!);
        }
        if (form.Get("rule") is { Length: > 0 } rule)
        {
            var target = new GroupTarget(form.Get("target"), form.Get("folderof") is { Length: > 0 } f ? f : null);
            var input = rule switch
            {
                "group" => new SaveRuleInput(group, null, target.Target, target.Folder),
                "sender" when place.Sender is { } s => new SaveRuleInput(null, [s], target.Target, target.Folder),
                _ => new SaveRuleInput(null, form.GetAll("who"), target.Target, target.Folder),
            };
            var saved = await c.Run(saveRule, input);
            return saved.Ok ? PageResult.Redirect(here, "tidy.did_rule") : PageResult.Again(saved.Error!);
        }
        if (form.Get("unsubscribe") is { Length: > 0 } sender)
        {
            var done = await c.Run(unsubscribe, new UnsubscribeInput(sender, form.Get("way"), form.Get("shown")));
            // not what the question showed: nothing was sent, the question comes again with what it is now
            if (!done.Ok && done.Error!.Code == Unsubscriber.Refused.Code) return PageResult.Redirect(place.With(("ask", "unsubscribe"), ("failed", "1")));
            if (!done.Ok && done.Error!.Code == Unsubscriber.Changed.Code) return PageResult.Redirect(place.With(("ask", "unsubscribe"), ("way", form.Get("way")), ("changed", "1")));
            if (!done.Ok) return PageResult.Again(done.Error!);
            if (done.Value.How != Unsubscribed.Link) return PageResult.Redirect(here, "tidy.did_unsubscribed");
            _link = done.Value.Link;
            _place = place;
            return PageResult.Render();
        }
        return PageResult.Redirect(here);
    }

    /// <summary>The "no" a box stands for: "s:address" a sender, "m:account:id" a mail.</summary>
    private static RefusalInput? Refusal(string group, string value) =>
        value.StartsWith("s:", StringComparison.Ordinal) ? new RefusalInput(group, Sender: value[2..])
        : value.StartsWith("m:", StringComparison.Ordinal) && value.Split(':', 3) is [_, var account, var id] && Guid.TryParse(account, out var a) ? new RefusalInput(group, Account: a, Id: id)
        : null;

    public override void Define(PageBody page)
    {
        if (_link is { } link)
        {
            page.Title("tidy.unsubscribe").Back(_place.With()).Place("/tidy");
            page.Add(new Card(null, new OpenLink(link)));
            return;
        }
        if (_group is not { } group) return;
        // the group is the page's name (beside the arrow back, in the phone's bar); its row holds the keys
        page.Title("tidy.group." + group.Group).HeadUnseen().SearchInPage().Back(TidyWords.Address("/tidy", ("off", _place.Off))).Place("/tidy");
        var here = _place.With();
        page.Add(new Head(group, _place));
        page.Add(new Base.Ui.Form(here) { Id = Act, Layout = "" });
        page.Add(new Mail.Compose.ComposeScripts());
        page.Add(new TidyCounts());
        page.Add(new Columns(group, _senders, _mails, _rules, _place, _conversation, _shown, _kept));
        page.Add(new Bar(group, _senders, _place));
        if (_noUnsubscribe is { } why) page.Add(Notice.Danger("err." + why.Code));
        Dialogs(page, group);
    }

    private void Dialogs(PageBody page, GroupSummary group)
    {
        var close = _place.With();
        if (_ask == "unsubscribe" && _preview is { } p && _place.Sender is { } s)
        {
            var name = _senders.Senders.FirstOrDefault(x => x.Address == s)?.Name ?? s;
            page.AddDialog(new UnsubscribeDialog(p, name, close, s, _why));
        }
        if (_ask == "rule") page.AddDialog(new RuleDialog(group, _senders, _place));
        if (_ask == "folder") page.AddDialog(new FolderDialog(_place, _owner));
    }

    /// <summary>The question before unsubscribing: everything the press does stands in it, so nothing else can happen behind it.</summary>
    private sealed class UnsubscribeDialog(UnsubscribePreview p, string name, string close, string sender, string? why) : IComponent
    {
        public void Write(ref Html h)
        {
            const string form = "tidy-unsubscribe";
            var question = p.Way switch { Unsubscribed.OneClick => "tidy.unsubscribe.oneclick", Unsubscribed.Mail => "tidy.unsubscribe.mail", _ => "tidy.unsubscribe.link" };
            List<(string, IComponent)> facts = [("tidy.unsubscribe.to", new Base.Ui.Text(p.Target))];
            if (p.Way == Unsubscribed.Mail) facts.AddRange([("tidy.unsubscribe.from", new Base.Ui.Text(p.From!)), ("tidy.unsubscribe.subject", new Base.Ui.Text(p.Subject!)), ("tidy.unsubscribe.text", new Base.Ui.Text(p.Text!))]);
            new DialogCard("tidy.unsubscribe.title", close,
                [.. why is null ? Array.Empty<IComponent>() : [Notice.Warn(why)], new Muted(question), new Facts([.. facts]),
                    new Base.Ui.Form(close, new HiddenField("unsubscribe", sender), new HiddenField("way", p.Way), new HiddenField("shown", p.Shown)) { Id = form, Layout = "" }],
                [],
                [new LinkButton(close, "common.cancel", ButtonKind.Quiet), new Button(p.Way == Unsubscribed.Link ? "tidy.unsubscribe.open" : "tidy.unsubscribe", ButtonKind.Primary) { FormId = form }], size: 's')
            { Over = true, TitleValues = [("name", Shown.Of(name))] }.Write(ref h);          // over the page also without script: the bar of the page never lies on the text
        }
    }

    private sealed class OpenLink(string link) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.P); h.T("tidy.unsubscribe.there"); h.Close(Tag.P);
            h.Open(Tag.P); h.Open(Tag.A); h.Set(Attr.Href, link); h.NewTab(); h.Text(Shown.Of(link)); h.Close(Tag.A); h.Close(Tag.P);
        }
    }

    private sealed class Head(GroupSummary group, GroupPlace place) : IComponent
    {
        public void Write(ref Html h)
        {
            var folder = group.Target.Target == TargetKind.Folder ? group.Target.Folder ?? h.Plain("tidy.to.folder") : h.Plain("tidy.to.folder");
            new WorkRow(TidyWords.Name(ref h, group.Group), new SegmentPost("to", "tidy.where", Act,
            [
                new(TargetKind.Archive, h.Plain("tidy.to.archive"), Ic.Archive, group.Target.Target == TargetKind.Archive),
                new(TargetKind.Folder, folder, Ic.Folder, group.Target.Target == TargetKind.Folder),
                new(TargetKind.Trash, h.Plain("tidy.to.trash"), Ic.Trash, group.Target.Target == TargetKind.Trash),
            ]))
            {
                Key = (place.With(("ask", "rule")), "tidy.from_now", Ic.Repeat), KeyOpensDialog = true, NameOnPhone = false,
            }.Write(ref h);
        }
    }

    /// <summary>"Ab jetzt immer": for the chosen sender, for the ticked senders (those listed), or for the whole group and its new senders.</summary>
    private sealed class RuleDialog(GroupSummary group, SendersView view, GroupPlace place) : IComponent
    {
        public void Write(ref Html h)
        {
            var into = TidyWords.Into(ref h, group.Target);
            var name = TidyWords.Name(ref h, group.Group);
            var choices = new List<IComponent> { new Muted(new Text(TidyWords.With(ref h, "tidy.rule.intro", ("into", into)))) };
            var hidden = new List<IComponent> { new HiddenField("target", group.Target.Target), new HiddenField("folderof", group.Target.Folder ?? "") };
            var chosen = view.Senders.FirstOrDefault(s => s.Address == place.Sender);
            if (chosen is not null) choices.Add(new Button("tidy.rule.sender", ButtonKind.Neutral) { Name = "rule", Value = "sender", Words = [("name", Shown.Of(chosen.Name))], FormId = "tidy-rule", Wide = true });
            if (view.Senders.Count is > 0 and <= SaveRuleInput.MaxSenders && !view.More)
            {
                choices.Add(new Button("tidy.rule.ticked", ButtonKind.Neutral) { Name = "rule", Value = "ticked", Words = [("n", TidyWords.Count(ref h, view.Senders.Count))], FormId = "tidy-rule", Wide = true });
                hidden.AddRange(view.Senders.Select(s => new HiddenField("who", s.Address)));
            }
            choices.Add(new Button("tidy.rule.group", ButtonKind.Primary) { Name = "rule", Value = "group", Words = [("group", name)], FormId = "tidy-rule", Wide = true });
            choices.Add(new Base.Ui.Form(place.With(), [.. hidden]) { Id = "tidy-rule", Layout = "" });
            new DialogCard("tidy.from_now", place.With(), [.. choices], [], [new LinkButton(place.With(), "common.cancel", ButtonKind.Quiet)], size: 's').Write(ref h);
        }
    }

    private sealed class FolderDialog(GroupPlace place, Guid owner) : IComponent
    {
        public void Write(ref Html h)
        {
            var names = BoxMenu.Labels(owner).ToList();
            var bills = Groups.DefaultTarget(Groups.Bills).Folder!;
            if (!names.Contains(bills, StringComparer.OrdinalIgnoreCase)) names.Insert(0, bills);
            var parts = new List<IComponent> { new Muted("tidy.folder.which") };
            var buttons = names.Take(60).Select(n => (IComponent)new Button("tidy.folder.one", ButtonKind.Neutral) { Name = "folder", Value = n, Words = [("name", Shown.Of(n))], IconName = Ic.Folder, FormId = "tidy-folder", Wide = true }).ToList();
            parts.AddRange(buttons);
            parts.Add(new Base.Ui.Form(place.With(), new HiddenField("to", TargetKind.Folder)) { Id = "tidy-folder", Layout = "" });
            new DialogCard("tidy.to.folder", place.With(), [.. parts], [], [new LinkButton(place.With(), "common.cancel", ButtonKind.Quiet)], size: 's').Write(ref h);
        }
    }

    private sealed class Columns(GroupSummary group, SendersView view, GroupMails list, IReadOnlyList<RuleView> rules, GroupPlace place, Conversation? open, (Guid Account, string Id) shown, KeptState kept) : IComponent
    {
        public void Write(ref Html h)
        {
            var step = place.Id.Length > 0 ? 2 : place.Sender is not null || place.All ? 1 : 0;
            var chosen = view.Senders.FirstOrDefault(s => s.Address == place.Sender);
            IComponent pane = open is null ? new Muted("tidy.pane.pick") : new MailPaneView(open, shown.Id, shown.Account, place, kept);
            var marked = open is null ? place : place with { Account = shown.Account, Id = shown.Id };          // only the row's mark: the step comes from the address
            new TriPane(
                new TriArea("tidy.senders", new TickRows("tidy-senders", "tidy.senders", SenderRows(ref h))),
                new TriArea("tidy.mails", new MailList(list, marked)) { Head = new ListHead(chosen, place), Bar = MailsBar(place), Id = "tidy-scroll" },
                new TriArea("tidy.pane", pane) { Plate = true, Id = "tidy-pane" })
            { Step = step, Fill = true }.Write(ref h);
        }

        // search, unread and order over the mails; they stand in the address, so opening a mail, the endless list, a tick and "back" keep them
        private static FilterBar MailsBar(GroupPlace place) => new("tidy.filter", place.Path,
        [
            FilterItem.Toggle("unread", "tidy.unread", place.Unread),
            FilterItem.Select("order", "tidy.order", [new(GroupOrder.Newest, "tidy.order.newest"), new(GroupOrder.Oldest, "tidy.order.oldest"), new(GroupOrder.Subject, "tidy.order.subject")],
                place.Order == GroupOrder.Newest ? "" : place.Order, GroupOrder.Newest),
        ])
        { SearchValue = place.Search, SearchPlaceholderKey = "tidy.search", Keep = place.Carried, KeyWord = true };

        private List<TickRow> SenderRows(ref Html h)
        {
            var (icon, cat) = TidyWords.Mark(group.Group);
            var total = view.Senders.Sum(s => (long)s.Count);
            var rows = new List<TickRow>(view.Senders.Count + 1)
            {
                new("*", view.Senders.Count == 1 ? h.Plain("tidy.senders.all.one") : TidyWords.With(ref h, "tidy.senders.all", ("n", TidyWords.Count(ref h, view.Senders.Count))))
                {
                    State = place.None ? TickState.Off : TickState.On, Name = "keep", Value = "all", FormId = Act, CheckLabel = h.Plain("tidy.senders.all_label"), Href = (place with { Sender = null, All = true, Id = "" }).With(),
                    Lead = new Lead(icon, "cat-" + cat + " cat-soft"), Line = TidyWords.Of(ref h, "tidy.count_mails", total), End = TidyWords.Count(ref h, place.None ? 0 : total), Strong = true,
                    Current = place.Sender is null, Count = (int)total,
                },
            };
            foreach (var s in view.Senders)
            {
                var (line, mark) = Says(ref h, s);
                rows.Add(new TickRow(s.Address, Shown.Of(s.Name))
                {
                    State = place.None ? TickState.Off : TickState.On, Name = "keep", Value = "s:" + s.Address, FormId = Act, CheckLabel = Shown.Of(s.Name), Href = (place with { Sender = s.Address, All = false, Id = "" }).With(),
                    Lead = new Avatar(s.Name) { Cat = TidyWords.Colour(s.Address), Size = AvatarSize.Row }, Line = line, LineIcon = mark, End = TidyWords.Count(ref h, place.None ? 0 : s.Count), Strong = true,
                    Current = place.Sender == s.Address, Count = s.Count,
                });
            }
            return rows;
        }

        // the rule that would take this sender, else how long ago a mail of theirs was read
        private (string Line, string? Icon) Says(ref Html h, SenderRow s)
        {
            var own = rules.FirstOrDefault(r => r.Group is null && r.Senders.Any(x => x.Address == s.Address && !x.Out));
            var whole = own ?? rules.FirstOrDefault(r => r.Group == group.Group && !r.Senders.Any(x => x.Address == s.Address && x.Out));
            if (whole is not null) return (TidyWords.With(ref h, "tidy.sender.always", ("into", TidyWords.Into(ref h, whole.Target))), Ic.Repeat);
            if (s.Unsubscribed is not null) return (h.Plain("tidy.unsubscribed"), Ic.Ban);
            if (s.NewestReadArrived is not { } at) return (h.Plain("tidy.sender.never_read"), null);
            return (TidyWords.With(ref h, "tidy.sender.read", ("day", TimeZoneInfo.ConvertTime(at, h.Context.Zone).ToString(h.Plain("tidy.rule.day_format"), System.Globalization.CultureInfo.InvariantCulture))), null);
        }
    }

    private sealed class ListHead(SenderRow? sender, GroupPlace place) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.A); h.Class("btn"u8); h.Class("ghost"u8); h.Class("icon-only"u8); h.Class("tri-back"u8); h.Set(Attr.Href, (place with { Sender = null, All = false, Id = "" }).With()); h.Set(Attr.Data("step"), "0");
            h.AttrT(Attr.AriaLabel, "tidy.back_senders"); h.AttrT(Attr.Title, "tidy.back_senders"); Icon.Write(ref h, Ic.Left); h.Close(Tag.A);
            if (sender is null) { h.Open(Tag.B); h.T("tidy.senders.every"); h.Close(Tag.B); return; }
            new Avatar(sender.Name) { Cat = TidyWords.Colour(sender.Address), Size = AvatarSize.Row }.Write(ref h);
            h.Open(Tag.B); h.Text(Shown.Of(sender.Name)); h.Close(Tag.B);
            new LinkButton(place.With(("ask", "unsubscribe")), sender.Unsubscribed is null ? "tidy.unsubscribe" : "tidy.unsubscribed", ButtonKind.Neutral) { IconName = sender.Unsubscribed is null ? Ic.Ban : Ic.Check, Dialog = true }.Write(ref h);
        }
    }

    private sealed class MailList(GroupMails list, GroupPlace place) : IComponent
    {
        public void Write(ref Html h)
        {
            if (list.Items.Count == 0) { new Muted("tidy.mails.none").Write(ref h); return; }
            MailRowsOf(ref h, list, place).Write(ref h);
            var listAt = ListPlace.At("tidy", list.Number, Size, list.Total, place.With());
            Pager.Numbered(listAt, "tidy-mails", place.More()).Write(ref h);
        }
    }

    internal static TickRows MailRowsOf(ref Html h, GroupMails list, GroupPlace place)
    {
        var rows = new List<TickRow>(list.Items.Count);
        foreach (var m in list.Items)
        {
            var address = ComposeChecks.AddressOf(m.From).ToLowerInvariant();
            var subject = Shown.Of(m.Subject);
            if (subject.Length == 0) subject = h.Plain("mail.nosubject");
            var line = place.Sender is null ? Shown.Of(SenderName.Of(m.From)) + " · " + Shown.Of(m.Snippet) : Shown.Of(m.Snippet);
            rows.Add(new TickRow(address, subject)
            {
                State = place.None ? TickState.Off : TickState.On, Name = "keep", Value = "m:" + m.AccountId.ToString("D") + ":" + m.GmailId, FormId = Act, CheckLabel = subject,
                Href = place.Mail(m.AccountId, m.GmailId), Pane = place.Pane(m.AccountId, m.GmailId), Line = line, End = TidyWords.Day(ref h, m.Date), Unread = !m.Seen,
                Current = m.AccountId == place.Account && m.GmailId == place.Id,
            });
        }
        return new TickRows("tidy-mails", "tidy.mails", rows);
    }

    private sealed class Bar(GroupSummary group, SendersView view, GroupPlace place) : IComponent
    {
        public void Write(ref Html h)
        {
            var total = view.Senders.Sum(s => (long)s.Count);
            var words = TidyWords.With(ref h, "tidy.bar.of_total", ("n", TidyWords.Count(ref h, total)));
            var more = TidyWords.With(ref h, "tidy.bar.of_total_into", ("into", TidyWords.Into(ref h, group.Target)));
            var back = TidyWords.Address("/tidy", ("off", place.None ? TidyWords.OffText([.. TidyWords.Off(place.Off), group.Group]) : place.Off));
            new SumBar("tidy.selection", new SumFigure(TidyWords.Count(ref h, place.None ? 0 : total), words) { More = more }, new SumKey("tidy.bar.take", Ic.Check) { Href = back, Primary = true, Group = group.Group }).Write(ref h);
        }
    }
}

/// <summary>The mail that is open beside the list: subject, sender, text or locked frame, and the two "keep" keys.</summary>
internal sealed class MailPaneView(Conversation v, string id, Guid account, GroupPlace place, KeptState kept) : IComponent
{
    public void Write(ref Html h)
    {
        var mail = v.Mails.FirstOrDefault(m => m.Id == id) ?? v.Mails.FirstOrDefault();
        if (mail is null) { new Muted("tidy.pane.pick").Write(ref h); return; }
        h.Open(Tag.P); h.Open(Tag.A); h.Class("btn"u8); h.Class("ghost"u8); h.Class("tri-back"u8); h.Class("third"u8); h.Set(Attr.Href, (place with { Id = "" }).With(("v", "1"))); h.Set(Attr.Data("step"), "1"); Icon.WriteSmall(ref h, Ic.Left); h.T("tidy.mails"); h.Close(Tag.A); h.Close(Tag.P);
        h.Open(Tag.H2); if (v.Subject.Length == 0) h.T("mail.nosubject"); else h.Text(Shown.Of(v.Subject)); h.Close(Tag.H2);
        var name = Shown.Of(SenderName.Of(mail.From));
        // the head of a mail as on the reading page; what follows stands with room between
        h.Open(Tag.Div); h.Class("stack"u8);
        new RowList(new ListRow(new Avatar(name) { Cat = TidyWords.Colour(mail.From), Size = AvatarSize.Row }, new Text(name), new Text(TidyWords.Day(ref h, mail.Date)))).Write(ref h);
        if (mail.Framed) new LockedFrame(MailHtmlPage.Address(account, mail.Id)) { Size = mail.Size }.Write(ref h);
        else if (mail.Text.Length > 0) new MailText(mail.Text).Write(ref h);
        else new Muted("mail.notext").Write(ref h);
        var action = place.With();
        var address = ComposeChecks.AddressOf(mail.From).ToLowerInvariant();
        new Base.Ui.Form(action,
            new El(Tag.Div,
                new Button(kept.Mail ? "tidy.pane.take" : "tidy.pane.keep", ButtonKind.Neutral) { Name = "keep", Value = (kept.Mail ? "b:" : "") + "m:" + account.ToString("D") + ":" + mail.Id, IconName = kept.Mail ? Ic.Check : Ic.HeartLine },
                new Button(kept.Sender ? "tidy.pane.take_all" : "tidy.pane.keep_all", ButtonKind.Neutral) { Name = "keep", Value = (kept.Sender ? "b:" : "") + "s:" + address, IconName = kept.Sender ? Ic.Check : Ic.User, Words = [("name", name)] })
                .Class("cluster")) { Layout = "" }.Write(ref h);
        h.Close(Tag.Div);
    }
}

/// <summary>More rows of the mails of a group, for the endless list.</summary>
[Part("/tidy/mails", "mail.write")]
public sealed class TidyMailsPart(ReadTidyMails mails) : Part
{
    private GroupPlace _place = new("", null, false, Guid.Empty, "", 1, null, false);
    private GroupMails _list = new([], 0, 1);

    public override async ValueTask Load(PageContext c)
    {
        var group = c.Query("group") ?? "";
        if (!Groups.All.Contains(group)) { c.Fail(Error.NotFound("tidy.group_not_found", "There is no such group.")); return; }
        _place = GroupPlace.Read(c, group);
        var list = await c.Run(mails, _place.Query(TidyMailsPage.Size));
        if (!list.Ok) { c.Fail(list.Error!); return; }
        _list = list.Value;
    }

    public override IComponent Define() => new Rows(_list, _place);

    private sealed class Rows(GroupMails list, GroupPlace place) : IComponent
    {
        public void Write(ref Html h) => TidyMailsPage.MailRowsOf(ref h, list, place).Write(ref h);
    }
}

/// <summary>One mail beside the list, fetched by the script of the three areas. It is not marked read.</summary>
[Part("/tidy/mail", "mail.write"), Budget(Trips = 9, Kb = 500, Ms = 250)]
public sealed class TidyMailPart(ReadConversation conversation, ReadTidyKept keptState) : Part
{
    private GroupPlace _place = new("", null, false, Guid.Empty, "", 1, null, false);
    private Conversation? _open;
    private KeptState _kept = new();

    public override async ValueTask Load(PageContext c)
    {
        var group = c.Query("group") ?? "";
        if (!Groups.All.Contains(group)) { c.Fail(Error.NotFound("tidy.group_not_found", "There is no such group.")); return; }
        _place = GroupPlace.Read(c, group);
        var open = await c.Run(conversation, new ConversationQuery(_place.Account, _place.Id, false, false));
        if (!open.Ok) { c.Fail(open.Error!); return; }
        _open = open.Value;
        var state = await c.Run(keptState, new KeptQuery(group, _place.Account, _place.Id));
        if (state.Ok) _kept = state.Value;
    }

    public override IComponent Define() => new MailPaneView(_open!, _place.Id, _place.Account, _place, _kept);
}
