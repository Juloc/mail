using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Organize;
using Mail.Places;
using Place = Mail.Places.Place;

namespace Mail.Reading;

/// <summary>
/// Reading a mail: the whole conversation, every mail open, the newest on top, each with its sender, recipients, date, text and files; Antworten, Allen antworten, Weiterleiten and the organizing actions in the page's actions. The address names the mail by its
/// lasting id, never by folder and number. The newest ten mails; "Frühere Mails zeigen" shows all (<c>?all=1</c>, a whole page). Opening it marks the unread mails shown as read (for a person who may change mail). Everything a mail
/// says is written as text (SEC-05). Without script the page is this state.
/// On a wide screen the list the mail was opened from stands at the left (base's <see cref="SplitView"/>, <see cref="BesideRows"/>), a live region; on a phone the mail stands alone. When that list cannot be had, the mail stands alone too.
/// </summary>
// The budget is declared because the conversation is read by an Execute service (it opens the mailbox): it asks Mail's copy, the store of accounts and, after marking, the copy again with its own connections (PERF-02), and the text of ten mails can be 200 kB.
// The list beside it is one trip from the copy; a search that must be asked again also asks the store of accounts and the rows of its hits, per account.
[Page("/mail/{account:guid}/{id}", "mail.read"), Budget(Trips = 8, Kb = 500)]
public sealed class MailPage(ReadConversation read, ListMail lists, Mail.Organize.OrganizeSwitches switches, TextCatalog texts) : Page
{
    private Beside? _beside;
    private MailList? _list;

    private Conversation? _conversation;
    private Error? _failed;
    private Guid _account;
    private string _id = "", _here = "/", _back = "/";
    private string? _images;          // the one mail whose pictures from outside the person asked for
    private bool _all, _mayWrite;

    public override async ValueTask Load(PageContext c)
    {
        _account = c.RouteGuid("account") ?? Guid.Empty;
        _id = c.Route("id") ?? "";
        _here = c.Here;
        _back = MailLink.Back(c.Query("from"));
        _all = c.Query("all") == "1";
        _images = c.Query(LockedFrame.ImagesParam);
        _mayWrite = c.Allows("mail.write");
        var result = await c.Run(read, new ConversationQuery(_account, _id, _all, _mayWrite));
        if (result.Ok) _conversation = result.Value;
        else
        {
            if (result.Error!.Code == ReadConversation.NotThere.Code) { c.Redirect(Gone.To(_back, Gone.Mail)); return; }          // it was here once: to the list, with words
            if (result.Error.Kind == ErrorKind.NotFound) { c.Fail(result.Error); return; }
            _failed = result.Error;          // the mailbox did not answer: the page says so and offers the same address again, never an empty mail
            c.Respond(_failed.Status);
        }
        // after the mail, so the list shows it as read. A mailbox that just did not answer is not asked again for a search
        var beside = Beside.Of(c.Caller!.UserId, c.Query("from"), _account, _id) with { Size = MailPages.Size(c) };
        // "page" is the list's page without script; without it the list starts where the mail was, and follows the mail when new mail has moved it
        beside = c.Query("page") is { } asked ? beside with { Page = MailPages.Asked(asked) } : beside with { Locate = true };
        if (_conversation is null or { Slow: true } && beside.Choice.Search.Length > 0) return;
        if (beside.Box is { } box) beside = beside with { Place = Place.OfBox(box, texts.For(c.Caller!.Language, c.Request.Headers.AcceptLanguage)) };
        var list = await c.Run(lists, beside.Query);
        if (list.Ok) (_beside, _list) = (beside, list.Value);
    }

    public override void Define(PageBody page)
    {
        page.Back(_back).Place(MailLink.PlaceOf(_back));
        page.Add(new Mail.Compose.ComposeScripts());
        page.Add(new MailMove());
        SplitPane entry;
        if (_conversation is not { } v)
        {
            page.Title("mail.title");
            entry = new SplitPane(new Card(null, new EmptyState(Ic.Alert, "mail.failed", ProblemKey(_failed!), _here, "mail.retry", Ic.Refresh))) { TitleKey = "mail.title" };
        }
        else
        {
            var subject = Shown.Of(v.Subject);
            if (subject.Length == 0) page.Title("mail.nosubject"); else page.TitleOf(subject);
            // a phone keeps the whole subject big above the mail and shows no cut copy of it in its bar, where the way back and the keys have the room
            page.KeepTitle();
            List<IComponent> parts = [new Tags(v)];
            if (v.Slow) parts.Add(new Card(null, Notice.Info("mail.slow_head"), new LinkButton(_here, "mail.retry", ButtonKind.Quiet) { IconName = Ic.Refresh }));
            foreach (var mail in v.Mails) parts.Add(new Card(null, [Head(mail, v.Address), .. Body(mail), .. Files(mail)]));
            if (v.Older > 0) parts.Add(new MoreLink(Older(), "mail.older", Ic.Down));
            if (_mayWrite && v.Mails.Count > 0 && !v.Slow)
            {
                page.Add(Actions(v));
                parts.Add(OrganizeForm(v));
            }
            entry = new SplitPane(new Stack(parts)) { TitleKey = subject.Length == 0 ? "mail.nosubject" : null, Title = subject.Length == 0 ? null : subject };
        }
        page.Add(new SplitView(List(), entry));
    }

    private SplitPane? List() => _beside is not { } b || _list is not { } list ? null
        : new SplitPane(new Stack([new LiveRegion("mail", b.PartAddress(list.Number), "/api/live/mail", new BesideRows(b, list)), .. (b.Pager(list) is { } pager ? [pager] : Array.Empty<IComponent>())]))
        {
            TitleKey = b.Place.Name is null ? b.Place.Key + ".title" : null,
            Title = b.Place.Name,
            // the search field of the place: it asks the list page, with the filters of the list kept
            Bar = new FilterBar("mail.filter", b.Place.Path, []) { SearchValue = b.Choice.Search, SearchPlaceholderKey = "mail.search", Keep = [.. b.Choice.Pairs()] },
        };

    /// <summary>The parts of the entry, one after the other.</summary>
    private sealed class Stack(IReadOnlyList<IComponent> parts) : IComponent
    {
        public void Write(ref Html h)
        {
            foreach (var p in parts) p.Write(ref h);
        }
    }

    private static string ProblemKey(Error error) => error.Code switch
    {
        "mail.slow" => "err.mail.slow",
        "mail.not_connected" => "err.mail.not_connected",
        "mail.auth_failed" => "err.mailbox.auth_failed",
        "mail.imap_disabled" => "err.mailbox.imap_disabled",
        "mail.tls_failed" => "err.mailbox.tls_failed",
        "mail.secret_unreadable" => "err.mailbox.secret_unreadable",
        _ => "err.mail.server_failed",
    };

    private string Older()
    {
        var address = MailLink.To(_account, _id, _back);
        return address + (address.Contains('?') ? "&all=1" : "?all=1");
    }

    private static IComponent Head(ShownMail m, string own)
    {
        var name = Shown.Of(SenderName.Of(m.From));
        var address = Shown.Of(ComposeChecks.AddressOf(m.From));
        return new RowList(new ListRow(new Avatar(name) { Cat = BesideRows.SenderColour(m.From) }, new Sender(name, address, m.Own), new Sent(m, own)));
    }

    /// <summary>The text of one mail, or its HTML in base's locked frame (<see cref="MailHtmlPage"/> answers it): no script, no form, no own origin. Pictures from outside are fetched by the server into a second frame (DECISIONS 61).</summary>
    private IComponent[] Body(ShownMail m)
    {
        List<IComponent> parts = [];
        if (m.TooBig) parts.Add(Notice.Info("mail.toobig"));
        if (m.Framed)
        {
            var address = MailHtmlPage.Address(_account, m.Id);
            // pictures from outside come by themselves; a suspicious mail only when the person asked, for this mail and this view
            var held = m.OutsidePictures && m.Suspicious && _images != m.Id;
            parts.Add(new LockedFrame(address)
            {
                Size = m.Size,
                ReplacedBy = m.OutsidePictures && !held ? address + "?" + MailHtmlPage.PicturesParam + "=1" : null,
                LoadImagesHref = held ? WithImages(m.Id) : null,
                NoteKey = "mail.suspicious",
                LoadKey = "mail.show_pictures",
            });
            return [.. parts];
        }
        if (m.Text.Length > 0) parts.Add(new MailText(m.Text));
        else if (!m.TooBig) parts.Add(new Muted("mail.notext"));
        if (m.Cut) parts.Add(Notice.Info("mail.cut"));
        return [.. parts];
    }

    /// <summary>This page again with the pictures from outside of this one suspicious mail; the others stay as they are.</summary>
    private string WithImages(string mailId)
    {
        var address = _all ? Older() : MailLink.To(_account, _id, _back);
        return address + (address.Contains('?') ? "&" : "?") + LockedFrame.ImagesParam + "=" + Uri.EscapeDataString(mailId);
    }

    // the pictures the HTML shows are no files beside it
    private static IReadOnlyList<ThreadFile> Separate(ShownMail m) => m.Framed ? [.. m.Files.Where(f => !f.Inline)] : m.Files;

    private IComponent[] Files(ShownMail m) =>
        Separate(m) is { Count: > 0 } files ? [new MailFiles("/mail/" + _account.ToString("D") + "/" + Uri.EscapeDataString(m.Id) + "/file/", files)] : [];

    private const string OrganizeFormId = "organize";

    /// <summary>
    /// What can be done with the conversation: the newest mail is answered or passed on (Antworten is the main action), and the organizing actions take every mail shown, by its id (<see cref="MailActPage"/>): archive (only when a shown mail
    /// lies in the inbox), move, mark unread, star, trash; a mail of the trash can be restored and, when that is switched on, deleted for good. Antworten, Allen antworten, Weiterleiten and Archivieren (or Wiederherstellen) are keys with
    /// their words; the others stand behind the dots (base's <c>InMenu</c>), the trash last and red.
    /// </summary>
    private ActionBar Actions(Conversation v)
    {
        var compose = "/compose?account=" + _account.ToString("D") + "&mail=" + Uri.EscapeDataString(v.Mails[0].Id) + "&mode=";
        List<IComponent> actions =
        [
            new LinkButton(compose + ComposeRequest.Reply, "mail.reply", ButtonKind.Primary) { IconName = Ic.Reply },
            new LinkButton(compose + ComposeRequest.ReplyAll, "mail.reply_all", ButtonKind.Quiet) { IconName = Ic.ReplyAll },
            new LinkButton(compose + ComposeRequest.Forward, "mail.forward", ButtonKind.Quiet) { IconName = Ic.Forward },
        ];
        if (v.InTrash)
        {
            actions.Add(Step("org.restore", MailActions.Restore, Ic.Refresh));
            if (switches.DeleteForever) actions.Add(Step("org.delete_forever", MailActions.DeleteForever, Ic.Trash, ButtonKind.QuietDanger));
        }
        else
        {
            if (v.InInbox) actions.Add(Step("org.archive", MailActions.Archive, Ic.Archive));
            actions.Add(Step("org.move", MailActions.Move, Ic.Folder, inMenu: true));
            actions.Add(Step("mail.mark_unread", MailActions.Unread, Ic.EyeOff, inMenu: true));
            actions.Add(v.Starred ? Step("org.unstar", MailActions.Unstar, Ic.Star, inMenu: true) : Step("org.star", MailActions.Star, Ic.StarLine, inMenu: true));
            actions.Add(Step("mail.to_trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger));
        }
        return new ActionBar(null, null, [.. actions]) { Pill = true };
    }

    private static Button Step(string key, string action, string icon, ButtonKind kind = ButtonKind.Quiet, bool inMenu = false) => new(key, kind) { FormId = OrganizeFormId, Name = "do", Value = action, IconName = icon, InMenu = inMenu };

    /// <summary>The form the organizing buttons send: which account, which mails, the list to lead back to and this page. Without script too.</summary>
    private Form OrganizeForm(Conversation v) =>
        new(MailTable.ActAddress,
        [
            new HiddenField("account", _account.ToString("D")),
            .. v.Mails.Select(m => new HiddenField("id", m.Id)),
            new HiddenField("next", _back),
            new HiddenField("page", _all ? Older() : MailLink.To(_account, _id, _back)),
        ])
        { Id = OrganizeFormId, Layout = "" };

    /// <summary>The line under the title: the account, where the mails lie, and how many there are.</summary>
    private sealed class Tags(Conversation v) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Open(Tag.Div); h.Class("cluster"u8);
            // the account in the quiet colour it has in the list (a tag without a mark)
            h.Gap(); h.Open(Tag.Span); h.Class("badge"); h.Class("cat-soft"); h.Text(Shown.Of(v.AccountName)); h.Close(Tag.Span);
            foreach (var f in v.Folders)
            {
                Badge.OfCategory(f.Role == "label" ? Shown.Of(f.Name) : h.Plain("nav." + f.Role), 9).Write(ref h);
            }
            h.Gap(); h.Open(Tag.Span); h.Class("muted"u8); h.Plural("mail.count", v.Mails.Count + v.Older); h.Close(Tag.Span);
            h.Close(Tag.Div);
        }
    }

    private sealed class Sender(string name, string address, bool own) : IComponent
    {
        public void Write(ref Html h)
        {
            h.Text(name.Length > 0 ? name : address);
            if (own) { h.Gap(); h.T("mail.you"); }
            if (name.Length > 0 && !string.Equals(name, address, StringComparison.OrdinalIgnoreCase))
            {
                h.Gap(); h.Open(Tag.Span); h.Class("muted"u8); h.Class("small"u8); h.Text("<"); h.Text(address); h.Text(">"); h.Close(Tag.Span);
            }
        }
    }

    private sealed class Sent(ShownMail m, string own) : IComponent
    {
        public void Write(ref Html h)
        {
            if (m.To.Count > 0) { h.T("mail.to"); h.Gap(); Names(ref h, m.To); h.Text(" · "); }
            if (m.Cc.Count > 0) { h.T("mail.cc"); h.Gap(); Names(ref h, m.Cc); h.Text(" · "); }
            h.Stamp(m.Date);
        }

        private void Names(ref Html h, IReadOnlyList<string> recipients)
        {
            const int Most = 20;
            for (var i = 0; i < recipients.Count && i < Most; i++)
            {
                if (i > 0) h.Text(", ");
                if (string.Equals(ComposeChecks.AddressOf(recipients[i]), own, StringComparison.OrdinalIgnoreCase)) h.T("mail.me");
                else h.Text(Shown.Of(recipients[i]));
            }
            if (recipients.Count > Most) { h.Text(" +"); h.Number(recipients.Count - Most); }
        }
    }
}
