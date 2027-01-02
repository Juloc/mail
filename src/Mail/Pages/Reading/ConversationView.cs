using Mail.Data.Mailbox;
using Base.Ui;
using Mail.Components;
using Mail.Compose;
using Mail.Inbox;
using Mail.Organize;
using Mail.Places;

namespace Mail.Reading;

/// <summary>The names of the two pieces of an opened mail that may be replaced by themselves: what stands above the pill (the newest mail) and what stands under it.</summary>
internal static class ConversationRegion
{
    public const string Top = "conversation.top", Rest = "conversation.rest";
}

/// <summary>
/// The mails of one opened conversation as components, written the same by the page and by its part (<see cref="MailConversationPart"/>), so that what arrives later changes only what is new. Everything a mail says is written
/// as text (SEC-05).
/// </summary>
internal sealed class ConversationView(Guid account, string id, string back, string here, bool all, string? images, bool mayWrite, Guid opening)
{
    public const string OrganizeFormId = "organize";

    public List<IComponent> Top(Conversation v)
    {
        List<IComponent> parts = [];
        // no way to try again while it is still being read: it comes by itself
        if (v.Pending && v.Slow) parts.Add(new Card(null, Notice.Info("mail.slow_head")));
        else if (v.Slow) parts.Add(new Card(null, Notice.Info("mail.slow_head"), new LinkButton(here, "mail.retry", ButtonKind.Quiet) { IconName = Ic.Refresh }));
        if (v.Mails.Count > 0)
        {
            // the sign-in code of the newest mail, large and one press to copy
            if (v.Mails[0].Code is { } code) parts.Add(new Card("mail.code", new CopyText(code, "mail.code_copy") { Form = PartForm.B }));
            parts.Add(Mail(v, v.Mails[0], 0));
        }
        return parts;
    }

    public List<IComponent> Rest(Conversation v, bool form)
    {
        List<IComponent> parts = [.. v.Mails.Skip(1).Select((m, i) => Mail(v, m, i + 1))];
        if (v.Older > 0) parts.Add(new MoreLink(Older(), "mail.older", Ic.Down));
        if (form && mayWrite) parts.Add(OrganizeForm(v));
        return parts;
    }

    public IComponent Region(string name, IReadOnlyList<IComponent> parts)
    {
        var address = "/mail/conversation?account=" + account.ToString("D") + "&id=" + Uri.EscapeDataString(id) + "&from=" + Uri.EscapeDataString(back) + (all ? "&all=1" : "")
            + (images is null ? "" : "&" + LockedFrame.ImagesParam + "=" + Uri.EscapeDataString(images)) + "&o=" + opening.ToString("N") + "&half=" + name;
        return new LiveRegion(name, address, "/api/live/mail", new MailColumn.Stack(parts)) { Waiting = true };
    }

    private Card Mail(Conversation v, ShownMail mail, int place)
    {
        // the name and the recipients in the head are plain links to this anchor inside the closed row: the browser opens it
        var anchor = "people-" + place.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(null, [Head(mail, v.Address, anchor, OneMenu(v, mail)), People(mail, anchor), .. Body(mail), .. Files(mail)]);
    }

    private static FoldRow People(ShownMail m, string anchor) =>
        new("mail.people", new MailPeople(m, anchor)) { Icon = Ic.User, Value = Shown.Of(ComposeChecks.AddressOf(m.From)), Whole = true, EmptyKey = "mail.people.none" };

    public static string Older(Guid account, string id, string back)
    {
        var address = MailLink.To(account, id, back);
        return address + (address.Contains('?') ? "&all=1" : "?all=1");
    }

    private string Older() => Older(account, id, back);

    // in a conversation of two or more, one mail can go to the trash alone; the page then shows the rest of it, at the address of another of its mails when the opened one left
    private Menu? OneMenu(Conversation v, ShownMail m)
    {
        if (!mayWrite || v.Slow || v.InTrash || v.Mails.Count + v.Older < 2 || v.Mails.FirstOrDefault(o => o.Id != m.Id) is not { } other) return null;
        var stays = m.Id == id ? MailLink.To(account, other.Id, back) : MailLink.To(account, id, back);
        return new Menu("common.more_choices", MenuItem.Post("mail.trash_only", ListAddress.Act, Ic.Trash, true,
            ("account", account.ToString("D")), ("id", m.Id), ("do", MailActions.Trash), ("next", back), ("page", stays), ("stay", "1")));
    }

    private static IComponent Head(ShownMail m, string own, string anchor, Menu? menu)
    {
        var name = Shown.Of(SenderName.Of(m.From));
        var address = Shown.Of(ComposeChecks.AddressOf(m.From));
        // without a name the head says the part before the "@": the whole address stands in the row under it
        var at = address.LastIndexOf('@');
        var said = at > 0 && string.Equals(name, address, StringComparison.OrdinalIgnoreCase) ? address[..at] : name;
        IComponent[] end = menu is null ? [] : [menu];
        return new RowList(new ListRow(new Avatar(name) { Cat = MailListRows.SenderColour(m.From) }, new Sender(said, anchor, m.Own), new Sent(m, own, anchor), end));
    }

    /// <summary>The text of one mail, or its HTML in base's locked frame (<see cref="MailHtmlPage"/> answers it): no script, no form, no own origin. Pictures from outside are fetched by the server into a second frame (DECISIONS 61).</summary>
    private IComponent[] Body(ShownMail m)
    {
        List<IComponent> parts = [];
        if (m.TooBig) parts.Add(Notice.Info("mail.toobig"));
        // a held back framed mail says it in its own place
        if (m.Suspicious && !m.Held) parts.Add(Notice.Warn("mail.suspicious_warning"));
        if (m.Framed)
        {
            // another address while pictures are still missing, so the frame is loaded anew when the whole mail is there
            var address = MailHtmlPage.Address(account, m.Id) + (m.Partial ? "?own=0" : "");
            // pictures from outside come by themselves; only held back ones when the person asked, for this mail and this view (DECISIONS 69)
            var held = m.Held && images != m.Id;
            parts.Add(new LockedFrame(address)
            {
                Size = m.Size,
                ReplacedBy = m.OutsidePictures && !held ? address + (m.Partial ? "&" : "?") + MailHtmlPage.PicturesParam + "=1" : null,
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

    /// <summary>This page again with the pictures from outside of this one held back mail; the others stay as they are.</summary>
    private string WithImages(string mailId)
    {
        var address = all ? Older() : MailLink.To(account, id, back);
        return address + (address.Contains('?') ? "&" : "?") + LockedFrame.ImagesParam + "=" + Uri.EscapeDataString(mailId);
    }

    // the pictures the HTML shows are no files beside it
    private static IReadOnlyList<ThreadFile> Separate(ShownMail m) => m.Framed ? [.. m.Files.Where(f => !f.Inline)] : m.Files;

    private IComponent[] Files(ShownMail m) =>
        Separate(m) is { Count: > 0 } files ? [new MailFiles("/mail/" + account.ToString("D") + "/" + Uri.EscapeDataString(m.Id) + "/file/", files)] : [];

    /// <summary>The form the organizing buttons send: which account, which mails, the list to lead back to and this page. Without script too.</summary>
    private Form OrganizeForm(Conversation v) =>
        new(ListAddress.Act,
        [
            new HiddenField("account", account.ToString("D")),
            .. v.Mails.Select(m => new HiddenField("id", m.Id)),
            new HiddenField("next", back),
            new HiddenField("page", all ? Older() : MailLink.To(account, id, back)),
        ])
        { Id = OrganizeFormId, Layout = "" };

    private static void Anchor(ref Html h, string anchor)
    {
        h.Open(Tag.A); h.Set(Attr.Href, "#" + anchor);
    }

    private sealed class Sender(string name, string anchor, bool own) : IComponent
    {
        public void Write(ref Html h)
        {
            if (name.Length > 0) { Anchor(ref h, anchor); h.Text(name); h.Close(Tag.A); }
            if (own) { h.Gap(); h.T("mail.you"); }
        }
    }

    private sealed class Sent(ShownMail m, string own, string anchor) : IComponent
    {
        public void Write(ref Html h)
        {
            if (m.To.Count > 0 || m.Cc.Count > 0)
            {
                Anchor(ref h, anchor);
                if (m.To.Count > 0) { h.T("mail.to"); h.Gap(); Names(ref h, m.To); }
                if (m.To.Count > 0 && m.Cc.Count > 0) h.Text(" · ");
                if (m.Cc.Count > 0) { h.T("mail.cc"); h.Gap(); Names(ref h, m.Cc); }
                h.Close(Tag.A);
                h.Text(" · ");
            }
            h.Stamp(m.Date);
        }

        private void Names(ref Html h, IReadOnlyList<string> recipients)
        {
            const int Most = 3;          // the row under the head names all of them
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
