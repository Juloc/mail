using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Inbox;
using Shown = Mail.Components.Shown;

namespace Mail.Tidy;

/// <summary>
/// The rules of "Aufräumen": where each moves mail, what it did last and in the last seven days (a small graph, the figures on mouse or finger), the new senders a group's rule met (named once, each can be taken out) and, where nothing
/// is moved yet, since when it holds. A rule is changed or deleted here.
/// </summary>
[Page("/tidy/rules", "mail.write", MaxBody = 16384), Budget(Calls = 2, Trips = 4, Ms = 150)]
public sealed class TidyRulesPage(ReadTidyRules rules, ReadTidyRuns runs, SetTidyRuleTarget setTarget, DeleteTidyRule delete, SetTidyRuleSender setSender, SeenTidyRules seen) : Page
{
    private IReadOnlyList<RuleView> _rules = [];
    private bool _hasRuns, _info;
    private Guid? _askDelete, _askFolder;
    private Guid _owner;

    public override async ValueTask Load(PageContext c)
    {
        _owner = c.Caller!.UserId;
        _info = c.Query("never") == "1";
        if (Guid.TryParse(c.Query("rule"), out var rule))
        {
            if (c.Query("ask") == "delete") _askDelete = rule;
            if (c.Query("ask") == "folder") _askFolder = rule;
        }
        var found = await c.Run(rules, default);
        if (!found.Ok) { c.Fail(found.Error!); return; }
        _rules = found.Value.Rules;
        var all = await c.Run(runs, default);
        if (all.Ok) _hasRuns = all.Value.Runs.Any(r => r.Total > 0);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        const string here = "/tidy/rules";
        if (form.Get("do") == "seen")
        {
            var done = await c.Run(seen, default);
            return done.Ok ? PageResult.Redirect(here) : PageResult.Again(done.Error!);
        }
        if (!Guid.TryParse(form.Get("rule"), out var id)) return PageResult.Redirect(here);
        if (form.Get("to") is { Length: > 0 } to)
        {
            if (to == TargetKind.Folder && form.Get("folder").Length == 0) return PageResult.Redirect(TidyWords.Address(here, ("ask", "folder"), ("rule", id.ToString("D"))));
            var set = await c.Run(setTarget, new RuleTargetInput(id, to, to == TargetKind.Folder ? form.Get("folder") : null));
            return set.Ok ? PageResult.Redirect(here) : PageResult.Again(set.Error!);
        }
        if (form.Get("delete") == "1")
        {
            var gone = await c.Run(delete, id);
            return gone.Ok ? PageResult.Redirect(here, "tidy.did_rule_gone") : PageResult.Again(gone.Error!);
        }
        if (form.Get("out") is { Length: > 0 } sender)
        {
            var moved = await c.Run(setSender, new RuleSenderInput(id, sender, true));
            return moved.Ok ? PageResult.Redirect(here, "tidy.did_sender_out") : PageResult.Again(moved.Error!);
        }
        return PageResult.Redirect(here);
    }

    public override void Define(PageBody page)
    {
        page.Title("tidy.title").HeadUnseen();
        page.Add(new TidyHead("rules", _rules.Count, _hasRuns, "/tidy/rules?never=1"));
        if (_rules.Count == 0) page.Add(new Card(null, new EmptyState(Ic.Repeat, "tidy.rules.empty", "tidy.rules.empty_text")));
        else page.Add(new Cards(_rules));
        if (_info) page.AddDialog(TidyNever.Dialog("/tidy/rules"));
        if (_askDelete is { } d && _rules.Any(r => r.Id == d))
            page.AddDialog(new Confirm("tidy.rule.delete_title", "tidy.rule.delete_text", null, null, "tidy.rule.delete", "/tidy/rules", "/tidy/rules") { Fields = [("rule", d.ToString("D")), ("delete", "1")] });
        if (_askFolder is { } f && _rules.Any(r => r.Id == f)) page.AddDialog(new FolderDialog(f, _owner));
    }

    private sealed class FolderDialog(Guid rule, Guid owner) : IComponent
    {
        public void Write(ref Html h)
        {
            var names = BoxMenu.Labels(owner).ToList();
            var bills = Groups.DefaultTarget(Groups.Bills).Folder!;
            if (!names.Contains(bills, StringComparer.OrdinalIgnoreCase)) names.Insert(0, bills);
            var parts = new List<IComponent> { new Muted("tidy.folder.which") };
            parts.AddRange(names.Take(60).Select(n => (IComponent)new Button("tidy.folder.one", ButtonKind.Neutral) { Name = "folder", Value = n, Words = [("name", Shown.Of(n))], IconName = Ic.Folder, FormId = "tidy-folder", Wide = true }));
            parts.Add(new Base.Ui.Form("/tidy/rules", new HiddenField("rule", rule.ToString("D")), new HiddenField("to", TargetKind.Folder)) { Id = "tidy-folder", Layout = "" });
            new DialogCard("tidy.to.folder", "/tidy/rules", [.. parts], [], [new LinkButton("/tidy/rules", "common.cancel", ButtonKind.Quiet)], size: 's').Write(ref h);
        }
    }

    private sealed class Cards(IReadOnlyList<RuleView> rules) : IComponent
    {
        public void Write(ref Html h)
        {
            var cards = new List<RuleCard>(rules.Count);
            foreach (var r in rules)
            {
                var form = "tidy-rule-" + r.Id.ToString("N");
                var title = Title(ref h, r);
                var (icon, cat) = r.Group is { } g ? TidyWords.Mark(g) : ("", 0);
                var first = r.Senders.FirstOrDefault(s => !s.Out)?.Address ?? "";
                var fresh = r.Senders.Where(s => s.New).ToList();
                var folder = r.Target.Target == TargetKind.Folder ? r.Target.Folder ?? h.Plain("tidy.to.folder") : h.Plain("tidy.to.folder");
                var note = new List<IComponent>();
                if (fresh.Count > 0)
                {
                    note.Add(new Text(fresh.Count == 1 ? h.Plain("tidy.rule.new.one") : TidyWords.With(ref h, "tidy.rule.new", ("n", TidyWords.Count(ref h, fresh.Count)))));
                    note.AddRange(fresh.Take(12).Select(s => (IComponent)new Button("tidy.rule.out", ButtonKind.Neutral) { Name = "out", Value = s.Address, Words = [("name", Shown.Of(s.Address))], IconName = Ic.X, FormId = form, Size = ButtonSize.Small }));
                    note.Add(new Button("tidy.rule.seen", ButtonKind.Tonal) { Name = "do", Value = "seen", FormId = form, Size = ButtonSize.Small });
                }
                cards.Add(new RuleCard(r.Group is null ? new Avatar(first) { Cat = TidyWords.Colour(first), Size = AvatarSize.Head } : new Lead(icon, "cat-" + cat + " cat-soft"), title, Says(ref h, r))
                {
                    Chart = Week(ref h, r),
                    Controls =
                    [
                        new Base.Ui.Form("/tidy/rules", new HiddenField("rule", r.Id.ToString("D"))) { Id = form, Layout = "" },
                        new SegmentPost("to", "tidy.where", form,
                        [
                            new(TargetKind.Archive, h.Plain("tidy.to.archive"), Ic.Archive, r.Target.Target == TargetKind.Archive),
                            new(TargetKind.Folder, folder, Ic.Folder, r.Target.Target == TargetKind.Folder),
                            new(TargetKind.Trash, h.Plain("tidy.to.trash"), Ic.Trash, r.Target.Target == TargetKind.Trash),
                        ]),
                        new LinkButton(TidyWords.Address("/tidy/rules", ("ask", "delete"), ("rule", r.Id.ToString("D"))), "tidy.rule.delete", ButtonKind.Neutral) { IconName = Ic.X, IconOnly = true, Dialog = true },
                    ],
                    Note = note,
                });
            }
            new RuleCards(cards).Write(ref h);
        }

        private static string Title(ref Html h, RuleView r)
        {
            if (r.Group is { } g) return TidyWords.With(ref h, "tidy.rule.all_of", ("group", TidyWords.Name(ref h, g)));
            var own = r.Senders.Where(s => !s.Out).Select(s => Shown.Of(s.Address)).ToList();
            return own.Count switch
            {
                0 => "",
                1 => own[0],
                _ => TidyWords.With(ref h, "tidy.rule.more_senders", ("name", own[0]), ("n", TidyWords.Count(ref h, own.Count - 1))),
            };
        }

        // when a mail is moved, and what happened last
        private static string Says(ref Html h, RuleView r) => Wait(ref h, r) + " · " + Lately(ref h, r);

        private static string Wait(ref Html h, RuleView r) => r.Group is null ? TidyWords.With(ref h, "tidy.rule.wait_by_kind", ("n", TidyWords.Count(ref h, r.WaitDays)))
            : r.WaitDays == 0 ? h.Plain("tidy.rule.wait_none") : TidyWords.Of(ref h, "tidy.rule.wait", r.WaitDays);

        private static string Lately(ref Html h, RuleView r)
        {
            if (r.Last is not { } last || last.Moved == 0) return TidyWords.With(ref h, "tidy.rule.since", ("day", TidyWords.Day(ref h, r.Created)));
            var moved = TidyWords.Of(ref h, "tidy.count_mails", last.Moved);
            return TidyWords.With(ref h, "tidy.rule.last", ("when", TidyWords.When(ref h, last.At)), ("mails", moved), ("into", TidyWords.Into(ref h, r.Target)));
        }

        // the last seven days, oldest first; each column says its day and number
        private static Spark Week(ref Html h, RuleView r)
        {
            var today = DateOnly.FromDateTime(h.Context.Now.UtcDateTime);
            var values = new double[7];
            Span<char> text = stackalloc char[Format.BufferSize];
            var moments = new SparkMoment[7];
            for (var i = 0; i < 7; i++)
            {
                var day = today.AddDays(i - 6);
                var moved = r.Week.Where(d => d.Day == day).Sum(d => d.Moved);
                values[i] = moved;
                var at = day.ToString(h.Plain("tidy.rule.day_format"), System.Globalization.CultureInfo.InvariantCulture);
                var span = new string(text[..Format.ShortDate(text, day, today, h.Texts.Format)]);
                moments[i] = new SparkMoment(at, TidyWords.Of(ref h, "tidy.count_mails", moved), span);
            }
            return new Spark(values) { Form = PartForm.B, Moments = moments, LabelKey = "tidy.rule.week" };
        }
    }
}
