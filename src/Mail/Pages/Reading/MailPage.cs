using Base.Core;
using Base.Ui;
using Base.Web.Settings;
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
/// On a wide screen the list the mail was opened from stands at the left or above (the person's <see cref="Arrangement"/>, the column of <see cref="MailColumn"/>), a live region; on a phone, with the arrangement "off" or when that
/// list cannot be had, the mail stands alone. The pill has "Vorige" and "Nächste"; with a list beside they stand only below 1280 px and lead
/// only to rows already loaded. With "off" the arrangement's switch stands beside the title. The switch leads to this page's own address with <c>pane</c>: the choice is stored and the mail stays open. The bar above the list asks
/// this page's address with <c>list</c> (where the mail came from): a search or filter leads to the list page.
/// </summary>
// The budget is declared because the conversation is read by an Execute service (it opens the mailbox): it asks Mail's copy, the store of accounts and, after marking, the copy again with its own connections (PERF-02), and the text of ten mails can be 200 kB.
// The list beside it is one trip from the copy; a search that must be asked again also asks the store of accounts and the rows of its hits, per account.
[Page("/mail/{account:guid}/{id}", "mail.read"), Budget(Trips = 8, Kb = 500)]
public sealed class MailPage(ReadConversation read, ListMail lists, Mail.Organize.OrganizeSwitches switches, SaveSettings save, TextCatalog texts) : Page
{
    private Beside? _beside;
    private MailList? _list;

    private Conversation? _conversation;
    private Error? _failed;
    private Neighbours.Found? _previous, _following;
    private Guid _account, _owner;
    private string _id = "", _here = "/", _back = "/";
    private string? _images;          // the one mail whose pictures from outside the person asked for
    private bool _all, _mayWrite, _unconfirmed;

    public override async ValueTask Load(PageContext c)
    {
        _account = c.RouteGuid("account") ?? Guid.Empty;
        _id = c.Route("id") ?? "";
        if (await PaneChoice.TakeAsync(c, save, PaneChoice.Without(c))) return;
        if (c.Query("list") is { } listed) { FromBar(c, listed); return; }
        _here = c.Here;
        _back = MailLink.Back(c.Query("from"));
        _all = c.Query("all") == "1";
        _images = c.Query(LockedFrame.ImagesParam);
        _mayWrite = c.Allows("mail.write");
        _owner = c.Caller!.UserId;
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
        if (!list.Ok) return;
        (_beside, _list) = (beside, list.Value);
        // beside a list the keys stand only where that list does not: the rows at hand are enough, no further question
        var around = new Neighbours(c, lists, beside, list.Value, _account, _id, [], loadedOnly: list.Value.Pane != Arrangement.Off);
        (_previous, _following) = (await around.PreviousAsync(), await around.NextAsync());
    }

    // the bar beside an opened mail: what it carries is compared with the list the mail came from; an unchanged one leads back to the mail
    private void FromBar(PageContext c, string listed)
    {
        var beside = Beside.Of(c.Caller!.UserId, listed, _account, _id);
        var asked = ListChoice.Read(c).In(beside.Place);
        var list = ListAddress.Of(beside.Place, asked);
        if (list != beside.Address) { c.Redirect(list); return; }
        c.Redirect(MailLink.To(_account, _id, beside.From));
    }

    public override void Define(PageBody page)
    {
        page.Back(_back).Place(MailLink.PlaceOf(_back)).SearchInPage();
        page.Add(new Mail.Compose.ComposeScripts());
        page.Add(new MailMove());
        SplitPane entry;
        var pane = _list?.Pane ?? Arrangement.Right;
        // the mail alone has no bar with the switch, so it stands beside the title
        var views = pane == Arrangement.Off ? MailColumn.Switch(pane).At(MailLink.To(_account, _id, _back)) : null;
        var accounts = _list?.Accounts ?? [];
        if (_conversation is not { } v)
        {
            page.Title("mail.title");
            entry = new SplitPane(new Card(null, new EmptyState(Ic.Alert, "mail.failed", ProblemKey(_failed!), _here, "mail.retry", Ic.Refresh))) { TitleKey = "mail.title", TitleEnd = views };
        }
        else
        {
            _unconfirmed = v.Unconfirmed;
            var subject = Shown.Of(v.Subject);
            if (subject.Length == 0) page.Title("mail.nosubject"); else page.TitleOf(subject);
            var facts = EntryFacts.Of(v.Mails.Count + v.Older, Math.Max(accounts.Count, BoxMenu.Accounts(_owner)), v.AccountName, [.. v.Folders.Select(f => (f.Role, f.Name))], v.InInbox);
            // with its line or the switch the title stands in the entry on every width; without either a phone keeps the whole subject big above the mail
            if (facts.Count == 0 && views is null) page.KeepTitle();
            List<IComponent> parts = [];
            if (v.Slow) parts.Add(new Card(null, Notice.Info("mail.slow_head"), new LinkButton(_here, "mail.retry", ButtonKind.Quiet) { IconName = Ic.Refresh }));
            var keys = Keys(v);
            if (keys is not null) page.Add(keys);
            for (var i = 0; i < v.Mails.Count; i++)
            {
                var mail = v.Mails[i];
                parts.Add(new Card(null, [Head(mail, v.Address, OneMenu(v, mail)), .. Body(mail), .. Files(mail)]));
                if (i == 0 && keys is not null) parts.Add(keys.Here);          // the pill stands under the newest mail
            }
            if (v.Older > 0) parts.Add(new MoreLink(Older(), "mail.older", Ic.Down));
            if (keys is not null && _mayWrite) parts.Add(OrganizeForm(v));
            entry = new SplitPane(new MailColumn.Stack(parts))
            {
                TitleKey = subject.Length == 0 ? "mail.nosubject" : null, Title = subject.Length == 0 ? null : subject,
                Line = facts.Count == 0 ? null : new EntryLine(facts),
                TitleEnd = views,
            };
        }
        page.Add(new SplitView(pane == Arrangement.Off ? null : List(accounts, pane), entry)
        {
            Look = SplitLook.Open, Divider = pane == Arrangement.Off ? null : pane == Arrangement.Below ? SplitDivider.Below : SplitDivider.Side,
        });
    }

    private SplitPane? List(IReadOnlyList<AccountChip> accounts, string pane)
    {
        if (_beside is not { } b || _list is not { } list) return null;
        List<IComponent> column = [];
        if (MailColumn.Tabs(b.Place, b.Choice, accounts) is { } tabs) column.Add(tabs);
        column.Add(new LiveRegion("mail", b.PartAddress(list.Number), "/api/live/mail", b.Rows(list)));
        if (b.Pager(list) is { } pager) column.Add(pager);
        if (list.More) column.Add(new Muted("search.more"));
        return new SplitPane(new MailColumn.Stack(column))
        {
            TitleKey = b.Place.Name is null ? b.Place.Key + ".title" : null,
            Title = b.Place.Name,
            Bar = MailColumn.Bar(b.Place, b.Choice, accounts, pane, "/mail/" + _account.ToString("D") + "/" + Uri.EscapeDataString(_id), [("list", _back)]),
        };
    }

    private static string ProblemKey(Error error) => error.Code switch
    {
        "mail.slow" => "err.mail.slow",
        "mail.not_connected" => "err.mail.not_connected",
        "mail.auth_failed" => "err.mail.sign_in",
        "mail.imap_disabled" => "err.mailbox.imap_disabled",
        "mail.tls_failed" => "err.mail.tls",
        "mail.secret_unreadable" => "err.mailbox.secret_unreadable",
        _ => "err.mail.server_failed",
    };

    private string Older()
    {
        var address = MailLink.To(_account, _id, _back);
        return address + (address.Contains('?') ? "&all=1" : "?all=1");
    }

    // in a conversation of two or more, one mail can go to the trash alone; the page then shows the rest of it, at the address of another of its mails when the opened one left
    private Menu? OneMenu(Conversation v, ShownMail m)
    {
        if (!_mayWrite || v.Slow || v.InTrash || v.Mails.Count + v.Older < 2 || v.Mails.FirstOrDefault(o => o.Id != m.Id) is not { } other) return null;
        var stays = m.Id == _id ? MailLink.To(_account, other.Id, _back) : MailLink.To(_account, _id, _back);
        return new Menu("common.more_choices", MenuItem.Post("mail.trash_only", ListAddress.Act, Ic.Trash, true,
            ("account", _account.ToString("D")), ("id", m.Id), ("do", MailActions.Trash), ("next", _back), ("page", stays), ("stay", "1")));
    }

    private static IComponent Head(ShownMail m, string own, Menu? menu)
    {
        var name = Shown.Of(SenderName.Of(m.From));
        var address = Shown.Of(ComposeChecks.AddressOf(m.From));
        IComponent[] end = menu is null ? [] : [menu];
        return new RowList(new ListRow(new Avatar(name) { Cat = MailListRows.SenderColour(m.From) }, new Sender(name, address, m.Own), new Sent(m, own), end));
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
                NoteKey = _unconfirmed ? "mail.unconfirmed" : "mail.suspicious",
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
    /// The pill under the newest mail: the newest mail is answered or passed on (Antworten is the main action), and the organizing actions take every mail shown, by its id (<see cref="MailActPage"/>): archive (only when a shown mail
    /// lies in the inbox), move, mark unread, star, trash; a mail of the trash can be restored and, when that is switched on, deleted for good. Antworten, Allen antworten, Weiterleiten and Archivieren (or Wiederherstellen) are keys with
    /// their words; the others stand behind the dots (base's <c>InMenu</c>), the trash last and red. "Vorige" and "Nächste" (with a list beside only below 1280 px). Null when there is nothing to offer.
    /// </summary>
    private ActionBar? Keys(Conversation v)
    {
        List<IComponent> actions = [];
        var organize = _mayWrite && v.Mails.Count > 0 && !v.Slow;
        if (organize)
        {
            var compose = "/compose?account=" + _account.ToString("D") + "&mail=" + Uri.EscapeDataString(v.Mails[0].Id) + "&mode=";
            actions.Add(new LinkButton(compose + ComposeRequest.Reply, "mail.reply", ButtonKind.Primary) { IconName = Ic.Reply });
            actions.Add(new LinkButton(compose + ComposeRequest.ReplyAll, "mail.reply_all", ButtonKind.Quiet) { IconName = Ic.ReplyAll });
            actions.Add(new LinkButton(compose + ComposeRequest.Forward, "mail.forward", ButtonKind.Quiet) { IconName = Ic.Forward });
            if (v.InTrash) actions.Add(Step("org.restore", MailActions.Restore, Ic.Undo));
            else if (v.InInbox) actions.Add(Step("org.archive", MailActions.Archive, Ic.Archive));
        }
        var below = _list?.Pane == Arrangement.Off ? 0 : 1280;
        // beside the list these two only stand under 1280 px: alone (a person who may not change mail) they would leave an empty pill there
        if (organize || below == 0)
        {
            if (_previous is { } before) actions.Add(new LinkButton(before.Address(_beside!), "mail.previous", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true, Below = below });
            if (_following is { } after) actions.Add(new LinkButton(after.Address(_beside!), "mail.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true, Below = below });
        }
        if (organize)
        {
            if (v.InTrash)
            {
                if (switches.DeleteForever) actions.Add(Step("org.delete_forever", MailActions.DeleteForever, Ic.Trash, ButtonKind.QuietDanger));
            }
            else
            {
                actions.Add(Step("org.move", MailActions.Move, Ic.Folder, inMenu: true));
                actions.Add(Step("mail.mark_unread", MailActions.Unread, Ic.EyeOff, inMenu: true));
                actions.Add(v.Starred ? Step("org.unstar", MailActions.Unstar, Ic.Star, inMenu: true) : Step("org.star", MailActions.Star, Ic.StarLine, inMenu: true));
                actions.Add(Step("org.trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger));
            }
        }
        return actions.Count == 0 ? null : new ActionBar(null, null, [.. actions]) { Pill = true, Place = ActionPlace.Under, IconsWhenNarrow = true };
    }

    private static Button Step(string key, string action, string icon, ButtonKind kind = ButtonKind.Quiet, bool inMenu = false) => new(key, kind) { FormId = OrganizeFormId, Name = "do", Value = action, IconName = icon, InMenu = inMenu };

    /// <summary>The form the organizing buttons send: which account, which mails, the list to lead back to and this page. Without script too.</summary>
    private Form OrganizeForm(Conversation v) =>
        new(ListAddress.Act,
        [
            new HiddenField("account", _account.ToString("D")),
            .. v.Mails.Select(m => new HiddenField("id", m.Id)),
            new HiddenField("next", _back),
            new HiddenField("page", _all ? Older() : MailLink.To(_account, _id, _back)),
        ])
        { Id = OrganizeFormId, Layout = "" };

    /// <summary>The quiet line under the title: how many mails (from two on), the account (when there are several) and the folders (when the mail is not in the inbox).</summary>
    private sealed class EntryLine(IReadOnlyList<EntryFacts.Fact> facts) : IComponent
    {
        public void Write(ref Html h)
        {
            for (var i = 0; i < facts.Count; i++)
            {
                var f = facts[i];
                if (i > 0) h.Text(" · ");
                if (f.Count > 0) h.Plural("mail.count", f.Count);
                else if (f.Role is { } role && role != "label") h.T("nav." + role);
                else h.Text(Shown.Of(f.Name));
            }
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
                else
                {
                    // the name alone (the address without one); the whole recipient is the tooltip
                    h.Open(Tag.Span); h.Set(Attr.Title, Shown.Of(recipients[i])); h.Text(Shown.Of(SenderName.Of(recipients[i]))); h.Close(Tag.Span);
                }
            }
            if (recipients.Count > Most) { h.Text(" +"); h.Number(recipients.Count - Most); }
        }
    }
}
