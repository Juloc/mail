namespace Base.Ui;

/// <summary>
/// The one row at the top of a working page (decision 990): a way back, the title, then keys and a choice at the right. The page's own head is left unseen (<see cref="PageBody.HeadUnseen"/>), so the title here is the visible one
/// and the <c>h1</c> stays for a screen reader. A phone hides the title when its bar already says it (<see cref="NameOnPhone"/>); <see cref="Key"/> is a link whose words only a wide screen shows.
/// </summary>
public sealed class WorkRow(string title, params IComponent[] end) : IComponent
{
    public string? Back { get; init; }
    public string BackKey { get; init; } = "common.back";
    public bool NameOnPhone { get; init; } = true;
    public (string Href, string TextKey, string Icon)? Key { get; init; }

    public void Write(ref Html h)
    {
        h.Use("c/WorkRow.css");
        h.Open(Tag.Div); h.Class("work-row"u8); if (!NameOnPhone) h.Class("bare"u8);
        if (Back is not null) new LinkButton(Back, BackKey, ButtonKind.Neutral) { IconName = Ic.Left, IconOnly = true }.Write(ref h);
        h.Open(Tag.Span); h.Class("work-row-name"u8); h.Set(Attr.AriaHidden, "true"); h.Text(title); h.Close(Tag.Span);
        if (Key is { } key)
        {
            h.Open(Tag.A); ButtonLook.Classes(ref h, ButtonKind.Neutral, false, false); h.Class("work-row-key"u8); h.Set(Attr.Href, key.Href); h.AttrT(Attr.Title, key.TextKey);
            Icon.WriteSmall(ref h, key.Icon); h.Open(Tag.Span); h.T(key.TextKey); h.Close(Tag.Span); h.Close(Tag.A);
        }
        foreach (var p in end) p.Write(ref h);
        h.Close(Tag.Div);
    }
}
