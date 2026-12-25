using Base.Service;
using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Data.Mailbox;
using Mail.Mailboxes;

namespace Mail.Settings;

/// <summary>The second line of a mailbox in the list: the address and when it was last synced ("abgeglichen"); before the first sync when it was last checked ("zuletzt geprüft"), or that it never was.</summary>
internal sealed class MailboxSub(MailAccount a) : IComponent
{
    public void Write(ref Html h)
    {
        if (a.Label != a.Address) { h.Text(a.Address); h.Text(" · "); }          // without a name of its own the address is the first line already
        if (a.SyncedAt is { } sync) h.T("mailbox.synced_at", "date", h.StampText(sync));
        else if (a.CheckedAt is { } at) h.T("mailbox.checked_at", "date", h.StampText(at)); else h.T("mailbox.never_checked");
        h.Text(" · "); h.T("mailbox.tag_" + a.Cleanup);
    }
}

/// <summary>"Postfächer", an area of the settings: the person's mailboxes; "Postfach verbinden" stands in the page's bar.</summary>
[Page(Address, Permissions.Session)]
public sealed class MailboxesPage(ListMailboxes list) : Page
{
    public const string Address = "/settings/mailboxes";
    private IReadOnlyList<MailAccount> _accounts = [];

    public override async ValueTask Load(PageContext c)
    {
        var r = await c.Run(list, default);
        if (!r.Ok) { c.Fail(r.Error!); return; }
        _accounts = r.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("mailbox.title").Layout("narrow stack").Add(new MailboxesCard(_accounts));
        page.Add(new ActionBar(null, null, new LinkButton(MailboxesCard.Base + "/new", "mailbox.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true }) { Pill = true });
    }
}

/// <summary>The name of a mailbox in the list, a link that opens its dialog over the page (without script the dialog's own page).</summary>
internal sealed class MailboxName(MailAccount a, string href) : IComponent
{
    public void Write(ref Html h)
    {
        h.Use("c/DialogHost.js");
        h.Open(Tag.A); h.Set(Attr.Href, href); h.Flag(Attr.DataDialog); h.Text(a.Label); h.Close(Tag.A);
    }
}

/// <summary>The person's mailboxes as a small list (pattern P3) with name, address and last sync; a tap opens the one dialog for it.</summary>
internal sealed class MailboxesCard(IReadOnlyList<MailAccount> accounts) : IComponent
{
    public const string Base = MailboxesPage.Address;

    public void Write(ref Html h)
    {
        if (accounts.Count == 0)
        {
            new Card(null, new EmptyState(Ic.Inbox, "mailbox.empty", "mailbox.empty_text")).Write(ref h);
            return;
        }
        // the name opens the mailbox; the "⋮" says both things a person looks for here in words
        var rows = accounts.Select(a => (IComponent)new ListRow(new Lead(Ic.Inbox), new MailboxName(a, $"{Base}/{a.Id}"), new MailboxSub(a),
            new Menu("mailbox.actions", MenuItem.Link("mailbox.change", $"{Base}/{a.Id}", Ic.Edit, dialog: true), MenuItem.Separator(), MenuItem.Link("mailbox.remove_do", $"{Base}/{a.Id}/remove", Ic.Trash, danger: true, dialog: true)) { AlignStart = false })).ToList();
        new Card(null, new RowList(rows) { }) { Flush = true }.Write(ref h);
    }
}

/// <summary>The one dialog for a new mailbox and for changing one (P3): the name, the address, the app password. No host and no port: Mail talks to Gmail only.</summary>
internal static class MailboxDialog
{
    public const string FormId = "mailbox-form";
    private const string TwoSteps = "https://myaccount.google.com/signinoptions/twosv", AppPasswords = "https://myaccount.google.com/apppasswords";

    private static LinkButton ToGoogle(string href, string key) => new(href, key, ButtonKind.Neutral) { IconName = Ic.External, NewTab = true, Mini = true };

    // the words, and under them the button
    private static El Step(string textKey, string href, string key) => new(Tag.Span, new T(textKey), new El(Tag.Br), ToGoogle(href, key));

    // whose mailbox it becomes: a browser may be signed in as somebody else than the one who thinks so
    private sealed class Whose(string name) : IComponent
    {
        public void Write(ref Html h) => h.T("mailbox.whose", "name", name);
    }

    public static void Define(PageBody page, FormState form, MailAccount? account, string person)
    {
        var edit = account is not null;
        var fields = new List<IComponent>
        {
            new FormControl("name", "mailbox.name", form, maxLength: 40, start: account?.Name ?? "").Hint("mailbox.name_hint").Hints("off").Required().Autofocus(),
            new FormControl("address", "mailbox.address", form, maxLength: 254, start: account?.Address ?? "").Hints("email", "email").Raw().Required(),
            // the level of the AI's cleaning up (KIT-02: the catalogue's choice; a native select, works without script); a failed post keeps the chosen one (decision 24)
            new FormSelect("cleanup", "mailbox.cleanup", form,
                [new Choice(Cleanup.Auto, "mailbox.cleanup_auto"), new Choice(Cleanup.Review, "mailbox.cleanup_review"), new Choice(Cleanup.Off, "mailbox.cleanup_off")], account?.Cleanup ?? Cleanup.Off).Hint("mailbox.cleanup_hint"),
            // S3: the coupon sources (both off by default); a failed post keeps the chosen label and the switch (decision 24). A new mailbox has no labels yet, so only "none" stands there.
            new FormSelect("coupon_folder", "mailbox.coupons", form,
                [new Choice("", "mailbox.coupons_none"), .. (account?.Labels ?? []).Select(l => new Choice(l.Id, "mailbox.coupons_none", Text: l.Name))], account?.CouponFolder ?? "").Hint("mailbox.coupons_hint"),
            new FormSwitch("coupon_promos", "mailbox.coupons_promos", form, account?.CouponPromos ?? false, "mailbox.coupons_promos_hint"),
            // never filled back: the field is empty on every visit; on an edit empty keeps the old password
            new FormControl("password", "mailbox.password", form, ControlKind.Password, 100).Hint(edit ? "mailbox.password_hint_edit" : "mailbox.password_hint").Hints("new-password").Reveal().NoEcho(),
        };
        // Google has no app passwords for an account without the confirmation in two steps and only says that the setting is not available: a new mailbox shows both steps and what that message means, before the field, right after the address
        // "Prüfen" stands at what it checks; the foot of the window keeps the keys that end it, so they fit on a phone
        var check = new Button("mailbox.check", ButtonKind.Neutral) { FormId = FormId, Name = "act", Value = "check", IconName = Ic.Refresh };
        if (edit) fields.Add(new El(Tag.Div, ToGoogle(AppPasswords, "mailbox.make_app_password"), check).Class("cluster"));
        else
        {
            var password = fields[^1];
            fields.RemoveAt(fields.Count - 1);
            fields.InsertRange(2, [new TextSteps(Step("mailbox.step_two", TwoSteps, "mailbox.step_two_do"), Step("mailbox.step_password", AppPasswords, "mailbox.make_app_password")) { LabelKey = "mailbox.steps" },
                new Muted("mailbox.step_not_there"), password, check]);
        }
        var body = new List<IComponent> { new ProblemNotice(form.Problem) };
        if (!edit) body.Add(new RowList([new ListRow(new Avatar(person), new Whose(person), new T("mailbox.whose_sub"))]));
        body.Add(new Form(edit ? $"{MailboxesCard.Base}/{account!.Id}" : MailboxesCard.Base + "/new", [.. fields]) { Id = FormId, Confirms = SaveMailbox.Purpose, Layout = "stack" });
        IComponent[] start = edit ? [new LinkButton($"{MailboxesCard.Base}/{account!.Id}/remove", "mailbox.remove", ButtonKind.Danger) { IconName = Ic.Trash, Dialog = true }] : [];
        page.AddDialog(new DialogCard(edit ? "mailbox.edit" : "mailbox.new", MailboxesPage.Address, [.. body], start,
            [
                new LinkButton(MailboxesPage.Address, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X },
                new Button("mailbox.save", ButtonKind.Primary) { FormId = FormId, Name = "act", Value = "save", IconName = Ic.Check },
            ]));
    }

    /// <summary>
    /// The post of both dialogs: "check" opens the mailbox and, when that works, saves it at once with the same input (the form's confirm field satisfies the step-up) and says how many mails are unread;
    /// a check that fails shows the form again with the name and address kept (the password is never echoed, FORM-02). Anything else saves (the check runs first inside the service, so a typo is caught).
    /// </summary>
    public static async ValueTask<PageResult> PostAsync(PageContext c, FormData form, Guid? id, CheckMailboxForm check, SaveMailbox save)
    {
        var input = new MailboxInput(id, form.Get("name"), form.Get("address"), form.Get("password"), form.Get("cleanup"), form.Get("coupon_folder"), form.Get("coupon_promos") == "1");
        if (form.Get("act") == "check")
        {
            var r = await c.Run(check, input);
            if (!r.Ok) return PageResult.Again(r.Error!);
            var kept = await c.Run(save, input);
            return kept.Ok
                ? PageResult.Redirect(MailboxesPage.Address, "mailbox.checked_saved", [("count", r.Value.Unread)])
                : PageResult.Again(kept.Error!);
        }
        var saved = await c.Run(save, input);
        return saved.Ok ? PageResult.Redirect(MailboxesPage.Address, "mailbox.saved") : PageResult.Again(saved.Error!);
    }
}

/// <summary>A new mailbox (a dialog page, P3).</summary>
[Page("/settings/mailboxes/new", Permissions.Session, MaxBody = 4096)]
public sealed class MailboxNewPage(CheckMailboxForm check, SaveMailbox save) : Page
{
    private string _person = "";

    public override ValueTask Load(PageContext c) { _person = c.Caller!.Name; return ValueTask.CompletedTask; }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        return await MailboxDialog.PostAsync(c, form, null, check, save);
    }

    public override void Define(PageBody page) { page.Title("mailbox.new"); MailboxDialog.Define(page, Form, null, _person); }
}

/// <summary>One mailbox of the person (a dialog page, P3): change it, check it, or go on to "Entfernen". Another person's is "not found".</summary>
[Page("/settings/mailboxes/{id:guid}", Permissions.Session, MaxBody = 4096)]
public sealed class MailboxEditPage(ReadMailbox read, CheckMailboxForm check, SaveMailbox save) : Page
{
    private MailAccount? _account;
    private static Guid IdOf(PageContext c) => c.RouteGuid("id") ?? Guid.Empty;

    public override async ValueTask Load(PageContext c)
    {
        var r = await c.Run(read, IdOf(c));
        if (!r.Ok) { c.Fail(r.Error!); return; }
        _account = r.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        return await MailboxDialog.PostAsync(c, form, IdOf(c), check, save);
    }

    public override void Define(PageBody page) { page.Title("mailbox.edit"); MailboxDialog.Define(page, Form, _account, ""); }
}

/// <summary>How many mails of the outbox go with the mailbox.</summary>
internal sealed class UnsentCount(int n) : IComponent
{
    public void Write(ref Html h) => h.Plural("mailbox.remove_unsent", n);
}

/// <summary>"Postfach trennen?" (P4): names the mailbox, says what goes (the copy of the headers) and what stays (the mail at Google).</summary>
[Page("/settings/mailboxes/{id:guid}/remove", Permissions.Session, MaxBody = 4096)]
public sealed class MailboxRemovePage(ReadMailbox read, RemoveMailbox remove, TextCatalog texts) : Page
{
    private MailAccount? _account;
    private string _title = "";

    private static Guid IdOf(PageContext c) => c.RouteGuid("id") ?? Guid.Empty;

    public override async ValueTask Load(PageContext c)
    {
        var r = await c.Run(read, IdOf(c));
        if (!r.Ok) { c.Fail(r.Error!); return; }
        _account = r.Value;
        // the heading and the tab hold plain words, so the name is put into them here
        _title = Base.Web.Notifications.PersonTexts.Plain(texts.For(c.Caller!.Language, c.Request.Headers.AcceptLanguage), "mailbox.remove_title", ("name", r.Value.Label));
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var done = await c.Run(remove, new MailboxPick(IdOf(c).ToString("D")));
        return done.Ok || done.Error!.Kind == ErrorKind.NotFound ? PageResult.Redirect(MailboxesPage.Address, "mailbox.removed") : PageResult.Again(done.Error!);
    }

    public override void Define(PageBody page)
    {
        var a = _account;
        page.TitleOf(_title).AddDialog(new ConfirmDialog("mailbox.remove_title", a is { Unsent: > 0 } ? [new Muted("mailbox.remove_text"), new Muted(new UnsentCount(a.Unsent))] : [new Muted("mailbox.remove_text")], "mailbox.remove_do", $"{MailboxesCard.Base}/{a?.Id}/remove", "/settings", problem: Form.Problem)
            { TitleValues = [("name", a?.Label ?? "")] });
    }
}
