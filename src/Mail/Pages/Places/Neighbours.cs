using Base.Ui;
using Mail.Inbox;
using Mail.Reading;

namespace Mail.Places;

/// <summary>Where the opened mail (or the conversation that holds it) stands among the rows of a list; -1 when it does not.</summary>
public static class RowPlace
{
    public static int Of(IReadOnlyList<MailRow> rows, Guid account, string id)
    {
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].AccountId == account && (rows[i].GmailId == id || rows[i].HoldsOpen)) return i;
        return -1;
    }
}

/// <summary>
/// The mails before and after the opened one in the list it was opened from (with its filter, order, page or search), across the pages: the next mail after it left (<see cref="MailActPage"/>) and the keys "Vorige" and "Nächste"
/// of the reading page. With <paramref name="loadedOnly"/> only the rows of <paramref name="list"/> are looked at (no further question). A row without a lasting id, or one of <paramref name="gone"/> (the mails that leave), is stepped over.
/// </summary>
internal sealed class Neighbours(PageContext c, ListMail lists, Beside beside, MailList list, Guid account, string opened, IReadOnlyList<string> gone, bool loadedOnly = false)
{
    /// <summary>A mail and the page of the list it stands on.</summary>
    public readonly record struct Found(MailRow Row, int Page)
    {
        public string Address(Beside beside) => MailLink.To(Row.AccountId, Row.GmailId, ListAddress.Of(beside.Place, beside.Choice, Page));
    }

    private int At() => RowPlace.Of(list.Items.Items, account, opened);

    private bool Stays(MailRow r) => MailLink.CanOpen(r.GmailId) && !r.HoldsOpen && !(r.AccountId == account && gone.Contains(r.GmailId, StringComparer.Ordinal));

    private async ValueTask<IReadOnlyList<MailRow>> PageOfAsync(int page)
    {
        var more = await c.Run(lists, beside.Query with { Page = page, Open = new OpenMail(account, opened, Locate: false) });
        return more.Ok ? more.Value.Items.Items : [];
    }

    /// <summary>The mail below the opened one; null at the end of the list.</summary>
    public async ValueTask<Found?> NextAsync()
    {
        var at = At();
        if (at < 0) return null;
        foreach (var r in list.Items.Items.Skip(at + 1))
            if (Stays(r)) return new Found(r, list.Number);
        if (loadedOnly || list.Number * (long)beside.Size >= list.Total) return null;
        foreach (var r in await PageOfAsync(list.Number + 1))
            if (Stays(r)) return new Found(r, list.Number);          // the list closes up: what was on the next page moves to this one
        return null;
    }

    /// <summary>The mail above the opened one; null at the top of the list.</summary>
    public async ValueTask<Found?> PreviousAsync()
    {
        var at = At();
        if (at < 0) return null;
        foreach (var r in list.Items.Items.Take(at).Reverse())
            if (Stays(r)) return new Found(r, list.Number);
        if (loadedOnly || list.Number <= 1) return null;
        foreach (var r in (await PageOfAsync(list.Number - 1)).Reverse())
            if (Stays(r)) return new Found(r, list.Number - 1);
        return null;
    }
}
