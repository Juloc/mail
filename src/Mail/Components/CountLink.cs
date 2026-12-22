using Base.Ui;

namespace Mail.Components;

/// <summary>A quiet link button whose text holds a number ("Nicht gesendet (2)"), with the markup of base's <c>LinkButton</c>. Stopgap (KIT-02): base's <c>LinkButton</c> takes no words for its text; switch to it when it does.</summary>
internal sealed class CountLink(string href, string labelKey, int count) : IComponent
{
    /// <summary>A plain link, for a line of text (a notice, which has its own icon).</summary>
    public bool Plain { get; init; }

    public void Write(ref Html h)
    {
        h.Open(Tag.A);
        if (!Plain) { h.Class("btn"u8); h.Class("ghost"u8); }
        h.Set(Attr.Href, href);
        if (!Plain) Icon.Write(ref h, Ic.Alert);
        h.T(labelKey, ("n", count));
        h.Close(Tag.A);
    }
}
