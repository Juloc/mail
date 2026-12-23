using Base.Core;
using Base.Ui;
using Mail.Components;
using Mail.Inbox;
using Mail.Places;
using Place = Mail.Places.Place;
using Microsoft.AspNetCore.WebUtilities;

namespace Mail.Reading;

/// <summary>
/// The list an opened mail was opened from, as its address <c>from</c> says it (place, search, filters, page), and the mail that is open. An address that is no list of mail of this app is the inbox. Whose mail is listed is
/// decided by <see cref="ListMail"/>, which names the caller: an account or a mail of another person named here shows and marks nothing. <paramref name="Page"/> is the page the list starts on; <paramref name="Locate"/>: when the
/// open mail is not on it (new mail came), the page it is on.
/// </summary>
internal sealed record Beside(Place Place, ListChoice Choice, string From, Guid Account, string Id, int Page = 1, bool Locate = false, int Size = ListPlace.DefaultSize, Box? Box = null)
{
    public static Beside Of(Guid owner, string? from, Guid account, string id)
    {
        var back = MailLink.Back(from);
        var parts = back.Split('?', 2);
        var box = BoxMenu.Find(owner, parts[0]);
        if ((Place.All.FirstOrDefault(p => p.Path == parts[0]) ?? (box is null ? null : Place.OfBox(box))) is not { } place) return new Beside(Place.Inbox, ListChoice.None, back, account, id);
        var query = QueryHelpers.ParseQuery(parts.Length > 1 ? parts[1] : "");
        string? One(string name) => query.TryGetValue(name, out var v) ? v.FirstOrDefault() : null;
        IEnumerable<string> All(string name) => query.TryGetValue(name, out var v) ? v.OfType<string>() : [];
        return new Beside(place, ListChoice.Read(One, All).In(place), back, account, id, MailPages.Asked(One("page")), Box: box);
    }

    /// <summary>A search is one answer: no pages, as on the list page.</summary>
    public bool Numbered => Choice.Search.Length == 0;

    /// <summary>The same question the list page asks, with the remembered answer for a search.</summary>
    public MailQuery Query => Choice.Query(Place, Page, Size) with { Remembered = true, Open = new OpenMail(Account, Id, Locate) };

    /// <summary>The address of the list without a page: what names it (its scroll place, the id of its rows).</summary>
    public string ListAddress => Numbered ? MailTable.Address(Place, Choice) : From;

    private string Part => "/mail/beside?account=" + Account.ToString("D") + "&id=" + Uri.EscapeDataString(Id) + "&from=" + Uri.EscapeDataString(ListAddress);

    /// <summary>The address of the live part of this list, for the page shown.</summary>
    public string PartAddress(int page) => Numbered ? Part + "&size=" + Size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&page=" + page.ToString(System.Globalization.CultureInfo.InvariantCulture) : Part;

    /// <summary>
    /// The pager of the list beside the mail (base's numbered pager, without the key "Page x of y"): the rows go on both ways, each further page asked of the live part. Its links without script are this mail's page with
    /// <c>page</c>. It stands after the live part, so new mail never starts it over. Base's <see cref="SplitList"/> takes no page numbers, so the id of its rows is computed here as it does (a stopgap, to base).
    /// </summary>
    public IComponent? Pager(MailList list) => !Numbered || list.Items.Items.Count == 0 ? null
        : Base.Ui.Pager.Numbered(ListPlace.At("beside", list.Number, Size, list.Total, MailLink.To(Account, Id, ListAddress)), RowsId(ListAddress), Part);

    internal static string RowsId(string address) => "rows-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(address)))[..12];
}

/// <summary>The rows beside an opened mail: base's <see cref="SplitList"/>, in the order of the list, the open mail marked. Every row keeps <c>from</c> with the page it stands on, so the list stays the same from mail to mail and the way back lands on it.</summary>
internal sealed class BesideRows(Beside beside, MailList list) : IComponent
{
    public void Write(ref Html h)
    {
        var rows = list.Items.Items;
        if (rows.Count == 0)
        {
            (beside.Choice.Filtered ? new EmptyState(Ic.Search, "mail.none.title", "mail.none.text") : new EmptyState(beside.Place.Icon, beside.Place.Key + ".empty", MailTable.EmptyText(beside.Place, true))).Write(ref h);
            return;
        }
        var from = beside.Numbered ? MailTable.Address(beside.Place, beside.Choice, list.Number) : beside.From;
        var several = (list.Accounts?.Count ?? 0) > 1 && beside.Place.Account is null;
        var split = new SplitRow[rows.Count];
        Span<char> when = stackalloc char[Format.BufferSize];
        for (var i = 0; i < split.Length; i++)
        {
            var r = rows[i];
            var zone = h.Context.Zone;
            var today = TimeZoneInfo.ConvertTime(r.Date, zone).Date == TimeZoneInfo.ConvertTime(h.Context.Now, zone).Date;
            var length = today ? Format.Clock(when, r.Date, zone) : Format.ShortDate(when, r.Date, h.Context.Now, zone, h.Texts.Format);
            // sent mail and drafts say whom they are to
            var recipients = beside.Place.Role is "sent" or "drafts";
            var (first, more) = recipients ? SenderName.Recipients(r.To) : (SenderName.Of(r.From), 0);
            var name = first.Length == 0 ? h.Plain("mail.no_recipient") : Shown.Of(first) + (more > 0 ? " +" + more.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
            var snippet = Shown.Of(r.Snippet);
            if (several && r.AccountName.Length > 0) snippet = snippet.Length > 0 ? Shown.Of(r.AccountName) + " · " + snippet : Shown.Of(r.AccountName);
            List<SplitMark> marks = [];
            if (r.HasAttachments) marks.Add(new SplitMark(Ic.Paperclip, "mail.attachments"));
            if (r.Starred) marks.Add(new SplitMark(Ic.Star, "mail.starred"));
            var open = MailLink.CanOpen(r.GmailId);
            split[i] = new SplitRow(r.AccountId.ToString("N") + "-" + (open ? r.GmailId : r.FolderId + "-" + r.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                open ? MailLink.To(r.AccountId, r.GmailId, from) : from, name, new string(when[..length]))
            {
                Lead = new Avatar(name) { Cat = SenderColour(recipients ? SenderName.Lines(r.To).FirstOrDefault() ?? "" : r.From), Size = AvatarSize.Row },
                Line = r.Subject.Length == 0 ? h.Plain("mail.nosubject") : Shown.Of(r.Subject),
                Third = snippet.Length > 0 ? snippet : null,
                Marks = marks,
                Unread = !r.Seen,
                Current = r.AccountId == beside.Account && r.GmailId == beside.Id,
            };
        }
        new SplitList(beside.ListAddress, "mail.list", split).Write(ref h);
        if (beside.Numbered) new MailRows(list.Number).Write(ref h);
    }

    /// <summary>One colour per sender, the same on every visit.</summary>
    public static int SenderColour(string from) => (int)(Shown.Of(Mail.Compose.ComposeChecks.AddressOf(from)).ToLowerInvariant().Aggregate(2166136261u, (x, ch) => (x ^ ch) * 16777619u) % 10);
}

/// <summary>The list beside an opened mail as a part, for its live region: new mail appears without a reload. Only the caller's mail, as on the list page.</summary>
[Part("/mail/beside", "mail.read")]
public sealed class MailBesidePart(ListMail list) : Part
{
    private Beside _beside = Beside.Of(Guid.Empty, null, Guid.Empty, "");
    private MailList _list = new(new Base.Core.Page<MailRow>([], null), false, null);

    public override async ValueTask Load(PageContext c)
    {
        _beside = Beside.Of(c.Caller!.UserId, c.Query("from"), Guid.TryParse(c.Query("account"), out var account) ? account : Guid.Empty, c.Query("id") ?? "")
            with { Page = MailPages.Asked(c.Query("page")), Size = MailPages.Size(c) };
        var result = await c.Run(list, _beside.Query);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _list = result.Value;
    }

    public override IComponent Define() => new BesideRows(_beside, _list);
}
