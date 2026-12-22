using Base.Ui;

namespace Mail.Components;

/// <summary>A quiet link button whose text holds a number ("Nicht gesendet (2)"), with the markup of base's <c>LinkButton</c>. Stopgap (KIT-02): base's <c>LinkButton</c> takes no words for its text; switch to it when it does.</summary>
internal sealed class CountLink(string href, string labelKey, int count) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.A); h.Class("btn"u8); h.Class("ghost"u8); h.Set(Attr.Href, href);
        Icon.Write(ref h, Ic.Alert);
        h.T(labelKey, ("n", count));
        h.Close(Tag.A);
    }
}
