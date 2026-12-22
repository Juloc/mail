using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Places;

namespace Mail.Reading;

/// <summary>
/// Reading a mail: the whole conversation, every mail open, the newest on top, each with its sender, recipients, date, text and files; Antworten, Allen antworten, Weiterleiten and the organizing actions in the page's actions. The address names the mail by its
/// lasting id, never by folder and number. The newest ten mails; "Frühere Mails zeigen" shows all (<c>?all=1</c>, a whole page). Opening it marks the unread mails shown as read (for a person who may change mail). Everything a mail
/// says is written as text (SEC-05). Without script the page is this state.
/// </summary>
// The budget is declared because the conversation is read by an Execute service (it opens the mailbox): it asks Mail's copy, the store of accounts and, after marking, the copy again with its own connections (PERF-02), and the text of ten mails can be 200 kB.
[Page("/mail/{account:guid}/{id}", "mail.read"), Budget(Trips = 5, Kb = 400)]
public sealed class MailPage(ReadConversation read, Mail.Organize.OrganizeSwitches switches) : Page
{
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
        if (result.Ok) { _conversation = result.Value; return; }
        if (result.Error!.Kind == ErrorKind.NotFound) { c.Fail(result.Error); return; }
        _failed = result.Error;          // the mailbox did not answer: the page says so and offers the same address again, never an empty mail
        c.Respond(_failed.Status);
    }

    public override void Define(PageBody page)
    {
        page.Back(_back).Place(MailLink.PlaceOf(_back)).Layout("narrow stack");
        if (_conversation is not { } v)
        {
            page.Title("mail.title");
            page.Add(new Card(null, new EmptyState(Ic.Alert, "mail.failed", ProblemKey(_failed!), _here, "mail.retry", Ic.Refresh)));
            return;
        }
        if (v.Subject.Length == 0) page.Title("mail.nosubject"); else page.TitleOf(Shown.Of(v.Subject));
        page.Add(new Tags(v));
        foreach (var mail in v.Mails) page.Add(new Card(null, [Head(mail, v.Address), .. Body(mail), .. Files(mail)]));
        if (v.Older > 0) page.Add(new MoreLink(Older(), "mail.older", Ic.Down));
        if (_mayWrite && v.Mails.Count > 0)
        {
            page.Add(Actions(v));
            page.Add(OrganizeForm(v));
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
        // one colour per sender, the same on every visit
        var colour = (int)(address.ToLowerInvariant().Aggregate(2166136261u, (x, ch) => (x ^ ch) * 16777619u) % 10);
        return new RowList(new ListRow(new Avatar(name) { Cat = colour }, new Sender(name, address, m.Own), new Sent(m, own)));
    }

    /// <summary>The text of one mail, or its HTML in base's locked frame (<see cref="MailHtmlPage"/> answers it): no script, no form, no own origin, pictures from outside only after "Bilder laden", which this page offers only for a mail that names some.</summary>
    private IComponent[] Body(ShownMail m)
    {
        List<IComponent> parts = [];
        if (m.TooBig) parts.Add(Notice.Info("mail.toobig"));
        if (m.Framed)
        {
            parts.Add(new LockedFrame(MailHtmlPage.Address(_account, m.Id)) { OutsideImages = _images == m.Id, LoadImagesHref = m.OutsidePictures ? WithImages(m.Id) : null });
            return [.. parts];
        }
        if (m.Text.Length > 0) parts.Add(new MailText(m.Text));
        else if (!m.TooBig) parts.Add(new Muted("mail.notext"));
        if (m.Cut) parts.Add(Notice.Info("mail.cut"));
        return [.. parts];
    }

    /// <summary>This page again with the pictures from outside of this one mail; the others stay blocked and keep their own link.</summary>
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
    /// lies in the inbox), move, trash, star, mark unread; a mail of the trash can be restored and, when that is switched on, deleted for good. They stand behind the dots, on a wide screen as base's bar puts them.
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
            actions.Add(Step("org.move", MailActions.Move, Ic.Folder));
            actions.Add(Step("mail.to_trash", MailActions.Trash, Ic.Trash, ButtonKind.QuietDanger));
            actions.Add(v.Starred ? Step("org.unstar", MailActions.Unstar, Ic.Minus) : Step("org.star", MailActions.Star, Ic.Star));
            actions.Add(Step("mail.mark_unread", MailActions.Unread, Ic.EyeOff));
        }
        return new ActionBar(null, null, [.. actions]) { Pill = true };
    }

    private static Button Step(string key, string action, string icon, ButtonKind kind = ButtonKind.Quiet) => new(key, kind) { FormId = OrganizeFormId, Name = "do", Value = action, IconName = icon };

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
            Badge.OfCategory(Shown.Of(v.AccountName), 6).Write(ref h);
            foreach (var f in v.Folders)
            {
                if (f.Role == "label") Badge.OfCategory(Shown.Of(f.Name), 9).Write(ref h);
                else Badge.Neutral("nav." + f.Role).Write(ref h);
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
