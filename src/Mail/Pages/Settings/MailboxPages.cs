using System.Globalization;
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

/// <summary>What the dialog shows besides the mailbox: whose it becomes, its kind, the servers that were just found and the word for "by itself".</summary>
internal sealed record DialogView(string Person, string Kind, FoundServers? Found = null, string Auto = "")
{
    public bool Other => Kind == AccountKind.Other;
}

/// <summary>
/// The one dialog for a new mailbox and for changing one (P3). Gmail: the name, the address, the app password; no host and no port. Another server: the name, the address, the password and then the two servers (left empty,
/// Mail asks the address's domain for them), large and in two columns from 900 px (rule 18: on a computer a window is wide, not long); a new mailbox picks the kind on top.
/// </summary>
internal static class MailboxDialog
{
    public const string FormId = "mailbox-form";
    private const string TwoSteps = "https://myaccount.google.com/signinoptions/twosv", AppPasswords = "https://myaccount.google.com/apppasswords";

    public static string New(string kind) => MailboxesCard.Base + "/new" + (kind == AccountKind.Other ? "?kind=other" : "");

    private static LinkButton ToGoogle(string href, string key) => new(href, key, ButtonKind.Neutral) { IconName = Ic.External, NewTab = true, Mini = true };

    // the words, and under them the button
    private static El Step(string textKey, string href, string key) => new(Tag.Span, new T(textKey), new El(Tag.Br), ToGoogle(href, key));

    // whose mailbox it becomes: a browser may be signed in as somebody else than the one who thinks so
    private sealed class Whose(string name) : IComponent
    {
        public void Write(ref Html h) => h.T("mailbox.whose", "name", name);
    }

    public static void Define(PageBody page, FormState form, MailAccount? account, DialogView view)
    {
        var edit = account is not null;
        var name = new FormControl("name", "mailbox.name", form, maxLength: 40, start: account?.Name ?? "").Hint("mailbox.name_hint").Hints("off").Required().Autofocus();
        var address = new FormControl("address", view.Other ? "mailbox.mail_address" : "mailbox.address", form, maxLength: 254, start: account?.Address ?? "").Hints("email", "email").Raw().Required();
        // never filled back: the field is empty on every visit; on an edit empty keeps the old password
        var password = new FormControl("password", view.Other ? "mailbox.other_password" : "mailbox.password", form, ControlKind.Password, view.Other ? 200 : 100)
            .Hint(edit ? "mailbox.password_hint_edit" : view.Other ? "mailbox.other_password_hint" : "mailbox.password_hint").Hints("new-password").Reveal().NoEcho();
        // "Prüfen" stands at what it checks; the foot of the window keeps the keys that end it, so they fit on a phone
        var check = new Button("mailbox.check", ButtonKind.Neutral) { FormId = FormId, Name = "act", Value = "check", IconName = Ic.Refresh };

        var fields = new List<IComponent> { name, address };
        if (!view.Other && !edit)
            // Google has no app passwords for an account without the confirmation in two steps and only says that the setting is not available: a new mailbox shows both steps and what that message means, before the field, right after the address
            fields.AddRange([new TextSteps(Step("mailbox.step_two", TwoSteps, "mailbox.step_two_do"), Step("mailbox.step_password", AppPasswords, "mailbox.make_app_password")) { LabelKey = "mailbox.steps" },
                new Muted("mailbox.step_not_there")]);
        fields.Add(password);
        if (!edit && !view.Other) fields.Add(check);
        if (view.Other)
        {
            // the check first: it is what Enter does
            var servers = Servers(form, account, view);
            servers.Add(new El(Tag.Div, check, new Button("mailbox.find", ButtonKind.Neutral) { FormId = FormId, Name = "act", Value = "find", IconName = Ic.Search, NoValidate = true }).Class("cluster"));
            fields = [new DialogCols([.. fields], [.. servers]) { LateColumns = true }];
        }
        // at another server the sign-in name and the AI's settings are seldom wanted right away: they stand under "Mehr Angaben"
        var rest = view.Other ? new List<IComponent> { new FormControl("user_name", "mailbox.user_name", form, maxLength: 254, start: account?.UserName ?? "").Hint("mailbox.user_name_hint").Hints("off").Raw() } : fields;
        // the level of the AI's cleaning up (KIT-02: the catalogue's choice; a native select, works without script); a failed post keeps the chosen one (decision 24)
        rest.Add(new FormSelect("cleanup", "mailbox.cleanup", form,
            [new Choice(Cleanup.Auto, "mailbox.cleanup_auto"), new Choice(Cleanup.Review, "mailbox.cleanup_review"), new Choice(Cleanup.Off, "mailbox.cleanup_off")], account?.Cleanup ?? Cleanup.Off).Hint("mailbox.cleanup_hint"));
        // S3: the coupon sources (both off by default); a failed post keeps the chosen label and the switch (decision 24). A new mailbox has no labels yet, so only "none" stands there.
        rest.Add(new FormSelect("coupon_folder", "mailbox.coupons", form,
            [new Choice("", "mailbox.coupons_none"), .. (account?.Labels ?? []).Select(l => new Choice(l.Id, "mailbox.coupons_none", Text: l.Name))], account?.CouponFolder ?? "").Hint("mailbox.coupons_hint"));
        if (!view.Other) fields.Add(new FormSwitch("coupon_promos", "mailbox.coupons_promos", form, account?.CouponPromos ?? false, "mailbox.coupons_promos_hint"));
        if (view.Other)
        {
            var set = account is not null && (account.UserName.Length > 0 || account.Cleanup != Cleanup.Off || account.CouponFolder.Length > 0);
            fields.Add(new FoldCard("mailbox.more", new DialogCols([.. rest.Take(2)], [.. rest.Skip(2)]) { LateColumns = true })
                { Quiet = true, Open = set || form.Value("user_name").Length > 0 || form.Error("user_name") is not null || form.Error("coupon_folder") is not null });
            if (account?.Cached is { Count: > 0 } cached) fields.Add(Folders(form, account, cached, view));
        }
        // what lies on the server (DECISIONS 74); a new mailbox keeps them
        if (edit) fields.Add(new FormSwitch("keep_texts", "mailbox.texts", form, account!.KeepTexts, "mailbox.texts_hint"));
        if (edit && account!.KeepTexts) fields.Add(new Muted(new TextsProgress(account.TextsKept, account.Mails)));
        if (!view.Other && edit) fields.Insert(fields.IndexOf(password) + 1, new El(Tag.Div, ToGoogle(AppPasswords, "mailbox.make_app_password"), check).Class("cluster"));

        var body = new List<IComponent> { new ProblemNotice(form.Problem) };
        // a lookup that found one way only says which field it left as it was
        if (view.Found is { } said)
            body.Add(said.ImapHost.Length == 0 ? Notice.Warn("mailbox.found_no_imap") : said.SmtpHost.Length == 0 ? Notice.Warn("mailbox.found_no_smtp") : Notice.Info("mailbox.found"));
        if (!edit)
        {
            body.Add(new Tabs("mailbox.kind", new NavLink(New(AccountKind.Gmail), "mailbox.kind_gmail", !view.Other), new NavLink(New(AccountKind.Other), "mailbox.kind_other", view.Other)) { Fit = true });
            body.Add(new RowList([new ListRow(new Avatar(view.Person), new Whose(view.Person), new T("mailbox.whose_sub"))]));
        }
        body.Add(new Form(edit ? $"{MailboxesCard.Base}/{account!.Id}" : New(view.Kind), [.. fields]) { Id = FormId, Confirms = SaveMailbox.Purpose, Layout = "stack" });
        IComponent[] start = edit ? [new LinkButton($"{MailboxesCard.Base}/{account!.Id}/remove", "mailbox.remove", ButtonKind.Danger) { IconName = Ic.Trash, Dialog = true }] : [];
        page.AddDialog(new DialogCard(edit ? "mailbox.edit" : "mailbox.new", MailboxesPage.Address, [.. body], start,
            [
                new LinkButton(MailboxesPage.Address, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X },
                new Button("mailbox.save", ButtonKind.Primary) { FormId = FormId, Name = "act", Value = "save", IconName = Ic.Check },
            ], view.Other ? 'l' : 'm'));
    }

    private static List<IComponent> Servers(FormState form, MailAccount? account, DialogView view)
    {
        var found = view.Found;
        // what a lookup found replaces what stood in the field (it was asked for, and a password must not go to the old server); what was not found stays
        (FormState State, string Start) At(string field, string? looked, string stored) => looked is { Length: > 0 } ? (FormState.Empty, looked) : (form, stored);
        string? Port(string? host, int? port) => host is { Length: > 0 } ? port?.ToString(CultureInfo.InvariantCulture) : null;
        var imap = At("imap_host", found?.ImapHost, account?.ImapHost ?? "");
        var smtp = At("smtp_host", found?.SmtpHost, account?.SmtpHost ?? "");
        var imapPort = At("imap_port", Port(found?.ImapHost, found?.ImapPort), (account?.ImapPort ?? 993).ToString(CultureInfo.InvariantCulture));
        var smtpPort = At("smtp_port", Port(found?.SmtpHost, found?.SmtpPort), (account?.SmtpPort ?? 465).ToString(CultureInfo.InvariantCulture));
        return
        [
            new FormControl("imap_host", "mailbox.imap_host", imap.State, maxLength: 253, start: imap.Start).Hint("mailbox.host_hint").Hints("off").Raw(),
            new FormControl("smtp_host", "mailbox.smtp_host", smtp.State, maxLength: 253, start: smtp.Start).Hints("off").Raw(),
            // the number says the way: 993 and 465 encrypted from the first byte, 143 and 587 by STARTTLS
            new FieldPair(
                new FormSelect("imap_port", "mailbox.imap_port", imapPort.State, [new Choice("993", "mailbox.port", Text: "993"), new Choice("143", "mailbox.port", Text: "143")], imapPort.Start),
                new FormSelect("smtp_port", "mailbox.smtp_port", smtpPort.State, [new Choice("465", "mailbox.port", Text: "465"), new Choice("587", "mailbox.port", Text: "587")], smtpPort.Start)),
        ];
    }

    // where the server marks no folder and names none, the person says which one it is; open when the archive or the trash is missing
    private static FoldCard Folders(FormState form, MailAccount account, IReadOnlyList<CachedFolder> cached, DialogView view)
    {
        var choosable = cached.Where(f => f.Role != "inbox").ToList();
        FormSelect Pick(string field, string key, string chosen, string role, bool make = false)
        {
            var taken = choosable.FirstOrDefault(f => f.Role == role);
            List<Choice> choices = [taken is null ? new Choice("", "mailbox.folder_none") : new Choice("", "mailbox.folder_auto", Text: view.Auto + " (" + taken.Name + ")"),
                .. choosable.Select(f => new Choice(f.Id, "mailbox.folder_auto", Text: f.Name))];
            if (make && taken is null) choices.Add(new Choice(MailboxInput.NewFolder, "mailbox.folder_new"));
            return new FormSelect(field, key, form, [.. choices], chosen);
        }
        return new FoldCard("mailbox.folders", new DialogCols(
            [Pick("archive_folder", "mailbox.folder_archive", account.Folders.Archive, "archive", make: true), Pick("trash_folder", "mailbox.folder_trash", account.Folders.Trash, "trash")],
            [Pick("sent_folder", "mailbox.folder_sent", account.Folders.Sent, "sent"), Pick("drafts_folder", "mailbox.folder_drafts", account.Folders.Drafts, "drafts")]) { LateColumns = true })
        { Quiet = true, Open = choosable.All(f => f.Role != "archive") || choosable.All(f => f.Role != "trash") };
    }

    /// <summary>
    /// The post of both dialogs: "check" opens the mailbox and, when that works, saves it at once with the same input (the form's confirm field satisfies the step-up) and says how many mails are unread;
    /// a check that fails shows the form again with what was typed kept (the password is never echoed, FORM-02). "find" asks for the servers; so does any post of a mailbox at another server with both left empty,
    /// which then shows them for a look before anything is opened with the password. Anything else saves (the check runs first inside the service, so a typo is caught).
    /// </summary>
    public static async ValueTask<(PageResult Result, FoundServers? Found)> PostAsync(PageContext c, FormData form, Guid? id, string kind, CheckMailboxForm check, SaveMailbox save, FindServers find, Func<ValueTask<string?>>? then = null)
    {
        var input = new MailboxInput(id, form.Get("name"), form.Get("address"), form.Get("password"), form.Get("cleanup"), form.Get("coupon_folder"), form.Get("coupon_promos") == "1")
        {
            Kind = kind, ImapHost = form.Get("imap_host"), SmtpHost = form.Get("smtp_host"), UserName = form.Get("user_name"),
            ImapPort = Port(form.Get("imap_port"), 993), SmtpPort = Port(form.Get("smtp_port"), 465),
            Folders = new(form.Get("drafts_folder"), form.Get("sent_folder"), form.Get("trash_folder"), form.Get("archive_folder")),
        };
        var act = form.Get("act");
        if (kind == AccountKind.Other && (act == "find" || (input.ImapHost.Trim().Length == 0 && input.SmtpHost.Trim().Length == 0)))
        {
            var servers = await c.Run(find, input.Address);
            // shown again with what was typed; "found" is no field of the form, so nothing is marked as wrong
            return servers.Ok
                ? (PageResult.ShowAgain(new Error(ErrorKind.Invalid, "invalid", "Look at the found servers.", new Dictionary<string, string> { ["found"] = "required" })), servers.Value)
                : (PageResult.Again(servers.Error!), null);
        }
        if (act == "check")
        {
            var r = await c.Run(check, input);
            if (!r.Ok) return (PageResult.Again(r.Error!), null);
            var kept = await c.Run(save, input);
            return (kept.Ok
                ? PageResult.Redirect(then is not null && await then() is { } asked ? asked : MailboxesPage.Address, "mailbox.checked_saved", [("count", r.Value.Unread)])
                : PageResult.Again(kept.Error!), null);
        }
        var saved = await c.Run(save, input);
        return (saved.Ok ? PageResult.Redirect(then is not null && await then() is { } question ? question : MailboxesPage.Address, "mailbox.saved") : PageResult.Again(saved.Error!), null);
    }

    // anything that is no number is a port that is not allowed
    private static int Port(string sent, int otherwise) => sent.Length == 0 ? otherwise : int.TryParse(sent, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0;
}

/// <summary>A new mailbox (a dialog page, P3); <c>?kind=other</c> is one at another server than Gmail.</summary>
[Page("/settings/mailboxes/new", Permissions.Session, MaxBody = 8192)]
public sealed class MailboxNewPage(CheckMailboxForm check, SaveMailbox save, FindServers find) : Page
{
    private string _person = "", _kind = AccountKind.Gmail;
    private FoundServers? _found;

    private void Read(PageContext c) => (_person, _kind) = (c.Caller!.Name, c.Query("kind") == AccountKind.Other ? AccountKind.Other : AccountKind.Gmail);

    public override ValueTask Load(PageContext c) { Read(c); return ValueTask.CompletedTask; }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        Read(c);
        (var result, _found) = await MailboxDialog.PostAsync(c, form, null, _kind, check, save, find);
        return result;
    }

    public override void Define(PageBody page) { page.Title("mailbox.new"); MailboxDialog.Define(page, Form, null, new(_person, _kind, _found)); }
}

/// <summary>One mailbox of the person (a dialog page, P3): change it, check it, or go on to "Entfernen". Another person's is "not found".</summary>
[Page("/settings/mailboxes/{id:guid}", Permissions.Session, MaxBody = 8192)]
public sealed class MailboxEditPage(ReadMailbox read, CheckMailboxForm check, SaveMailbox save, FindServers find, SetKeepTexts keep, TextCatalog texts) : Page
{
    private MailAccount? _account;
    private FoundServers? _found;
    private string _auto = "";
    private static Guid IdOf(PageContext c) => c.RouteGuid("id") ?? Guid.Empty;

    public override async ValueTask Load(PageContext c)
    {
        var r = await c.Run(read, IdOf(c));
        if (!r.Ok) { c.Fail(r.Error!); return; }
        _account = r.Value;
        _auto = Base.Web.Notifications.PersonTexts.Plain(texts.For(c.Caller!.Language, c.Request.Headers.AcceptLanguage), "mailbox.folder_auto");
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        // the kind is the stored one, never what a form says
        var stored = await c.Run(read, IdOf(c));
        if (!stored.Ok) { c.Fail(stored.Error!); return PageResult.Fail(stored.Error!); }
        (var result, _found) = await MailboxDialog.PostAsync(c, form, IdOf(c), stored.Value.Kind, check, save, find, async () =>
        {
            var wanted = form.Get("keep_texts") == "1";
            if (wanted == stored.Value.KeepTexts) return null;
            // switching off deletes what is kept: asked first, with the number
            if (!wanted && stored.Value.TextsKept > 0) return $"{MailboxesCard.Base}/{IdOf(c)}/texts";
            await c.Run(keep, new KeepTextsInput(IdOf(c), wanted));
            return null;
        });
        return result;
    }

    public override void Define(PageBody page) { page.Title("mailbox.edit"); MailboxDialog.Define(page, Form, _account, new("", _account?.Kind ?? AccountKind.Gmail, _found, _auto)); }
}

/// <summary>"12.400 von 26.600 Texten gespeichert".</summary>
internal sealed class TextsProgress(int kept, int all) : IComponent
{
    public void Write(ref Html h)
    {
        h.Number(kept); h.Gap(); h.T("mailbox.texts_of"); h.Gap(); h.Number(all); h.Gap(); h.T("mailbox.texts_kept");
    }
}

/// <summary>How many texts are deleted by switching off.</summary>
internal sealed class TextsGone(int n) : IComponent
{
    public void Write(ref Html h) => h.Plural("mailbox.texts_gone", n);
}

/// <summary>The question before the texts of a mailbox are deleted (C-33): how many.</summary>
[Page("/settings/mailboxes/{id:guid}/texts", Permissions.Session, MaxBody = 4096)]
public sealed class MailboxTextsPage(ReadMailbox read, SetKeepTexts keep) : Page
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
        var done = await c.Run(keep, new KeepTextsInput(IdOf(c), false));
        return done.Ok ? PageResult.Redirect(MailboxesPage.Address, "mailbox.saved") : PageResult.Again(done.Error!);
    }

    public override void Define(PageBody page)
    {
        var a = _account;
        page.Title("mailbox.texts_off_title").AddDialog(new ConfirmDialog("mailbox.texts_off_title", [new Muted(new TextsGone(a?.TextsKept ?? 0)), new Muted("mailbox.texts_off_text")], "mailbox.texts_off_do", $"{MailboxesCard.Base}/{a?.Id}/texts", "/settings", problem: Form.Problem));
    }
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
