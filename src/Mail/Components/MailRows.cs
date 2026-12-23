using System.Globalization;
using Base.Ui;

namespace Mail.Components;

/// <summary>
/// Stands in the live region of a numbered list of mail, after its rows, and makes base's live part and base's endless pager work together (<c>MailRows.js</c>): rows the person scrolled to stay when new mail comes, the place does
/// not move, no mail stands twice, and a table with page numbers finds its rows. A stopgap until base has this (CODE-07: to base). <paramref name="page"/> is the page the server wrote.
/// </summary>
public sealed class MailRows(int page) : IComponent
{
    private static readonly Tag Element = Tag.Custom("mail-rows");

    public void Write(ref Html h)
    {
        h.Use("m/MailRows.js");
        h.Open(Element); h.Set(Attr.Data("page"), page.ToString(CultureInfo.InvariantCulture)); h.Flag(Attr.Hidden); h.Close(Element);
    }
}
