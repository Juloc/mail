using Base.Ui;

namespace Mail.Components;

/// <summary>
/// STOPGAP until base's <c>ListRow</c> and <c>AddRow</c> can open a dialog (decision 483, P3): they write the same markup as the base's rows, with the mark that <c>DialogHost.js</c> reads, so a tap on the row opens its
/// address as a dialog over the page (and stays a link to its own page without script). Reported to the base chief chat; when the base has <c>Dialog</c> on its rows, switch to them and delete this file (CODE-07).
/// </summary>
internal sealed class DialogRow(string href, string icon, IComponent title, IComponent? sub) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Li);
        h.Open(Tag.A); h.Class("row"u8); h.Class("wrap"u8); h.Set(Attr.Href, href); h.Use("c/DialogHost.js"); h.Flag(Attr.DataDialog);
        new Lead(icon).Write(ref h);
        h.Open(Tag.Div); h.Class("g"u8);
        h.Open(Tag.Span); h.Class("rn"u8); title.Write(ref h); h.Close(Tag.Span);
        if (sub is not null) { h.Open(Tag.Span); h.Class("rm"u8); sub.Write(ref h); h.Close(Tag.Span); }
        h.Close(Tag.Div);
        Icon.Write(ref h, Ic.Right, "chev");
        h.Close(Tag.A);
        h.Close(Tag.Li);
    }
}

/// <summary>The last row of a list, "+ Postfach", that opens the new-entry dialog (the same stopgap as <see cref="DialogRow"/>).</summary>
internal sealed class DialogAddRow(string href, string textKey) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Li);
        h.Open(Tag.A); h.Class("addrow"u8); h.Set(Attr.Href, href); h.Use("c/DialogHost.js"); h.Flag(Attr.DataDialog);
        h.Open(Tag.Span); h.Class("dot"u8); Icon.Write(ref h, Ic.Plus); h.Close(Tag.Span);
        h.T(textKey);
        h.Close(Tag.A);
        h.Close(Tag.Li);
    }
}
