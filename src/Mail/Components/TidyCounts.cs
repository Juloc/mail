using Base.Ui;

namespace Mail.Components;

/// <summary>The script of the mails of a group (<c>TidyCounts.js</c>): a box that is turned dims what belongs to it and the figures count along. Without script every press writes the page again, so nothing is needed.</summary>
internal sealed class TidyCounts : IComponent
{
    public void Write(ref Html h) => h.Use("m/TidyCounts.js");
}
