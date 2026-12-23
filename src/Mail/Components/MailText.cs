using Base.Ui;
using Mail.Reading;

namespace Mail.Components;

/// <summary>Text from a mail as it is shown anywhere on a page: without the characters that turn the reading direction around, so a name, a subject or a file name cannot pose as another (SEC-05; the writer encodes it besides).</summary>
internal static class Shown
{
    public static string Of(string? text) => text is null ? "" : text.AsSpan().IndexOfAnyInRange('\u202A', '\u202E') < 0 && text.AsSpan().IndexOfAnyInRange('\u2066', '\u2069') < 0
        ? text : string.Concat(text.Where(c => c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069')));
}

/// <summary>The text of a mail: base's <see cref="PlainTextBody"/> (line breaks kept, only web addresses as links, each in a new tab), with quoted text folded behind "Zitierten Text zeigen" / "ausblenden" (it stays open when there is nothing but a quote).</summary>
internal sealed class MailText(string text) : IComponent
{
    public void Write(ref Html h)
    {
        var runs = QuoteSplit.Split(text);
        var onlyQuote = runs.All(r => r.Quote);
        foreach (var run in runs)
        {
            var folded = run.Quote && !onlyQuote;
            // base's quiet fold with its chevron, and its two words for closed and open
            if (folded)
            {
                h.Use("c/FoldQuiet.css");          // base's "more" look is in its stylesheet already
                h.Open(Tag.Details); h.Class("more-toggle"u8); h.Class("fold-quiet"u8); h.Class("muted"u8);
                h.Open(Tag.Summary);
                Icon.WriteSmall(ref h, Ic.Down, "fold-chevron");
                h.Open(Tag.Span); h.Class("more-on"u8); h.T("mail.quote"); h.Close(Tag.Span);
                h.Open(Tag.Span); h.Class("more-off"u8); h.T("mail.quote_hide"); h.Close(Tag.Span);
                h.Close(Tag.Summary);
            }
            new PlainTextBody(Shown.Of(run.Text)).Write(ref h);
            if (folded) h.Close(Tag.Details);
        }
    }
}
