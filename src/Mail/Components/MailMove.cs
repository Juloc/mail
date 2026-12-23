using Base.Ui;

namespace Mail.Components;

/// <summary>Brings the script of "Verschieben" (<c>MailMove.js</c>) and base's dialog to a page whose buttons ask for a folder.</summary>
public sealed class MailMove : IComponent
{
    public void Write(ref Html h)
    {
        h.Use("c/DialogHost.js");
        h.Use("m/MailMove.js");
    }
}
