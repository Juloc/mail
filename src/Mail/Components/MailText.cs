using System.Globalization;
using System.Text.RegularExpressions;
using Base.Ui;
using Mail.Reading;

namespace Mail.Components;

/// <summary>Text from a mail as it is shown anywhere on a page: without the characters that turn the reading direction around, so a name, a subject or a file name cannot pose as another (SEC-05; the writer encodes it besides).</summary>
internal static class Shown
{
    public static string Of(string? text) => text is null ? "" : text.AsSpan().IndexOfAnyInRange('\u202A', '\u202E') < 0 && text.AsSpan().IndexOfAnyInRange('\u2066', '\u2069') < 0
        ? text : string.Concat(text.Where(c => c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069')));
}

/// <summary>
/// The text of a mail: line breaks kept, the web addresses in it as links that open in a new tab, quoted text folded behind "Zitierten Text zeigen" (it stays open when there is nothing but a quote).
/// STOPGAP for the text and its links until base's <c>PlainTextBody</c> is in this app's base copy (base v2.0.1-dev.69; CODE-07): the same rules (only http and https, never an address with a control or format character,
/// <c>rel="noopener noreferrer"</c>). Then <see cref="Run"/> writes <c>PlainTextBody</c> and this class keeps the folding, which base has not.
/// </summary>
internal sealed partial class MailText(string text) : IComponent
{
    [GeneratedRegex(@"https?://[^\s<>""'`]{1,2000}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex Address();

    public void Write(ref Html h)
    {
        var runs = QuoteSplit.Split(text);
        var onlyQuote = runs.All(r => r.Quote);
        foreach (var run in runs)
        {
            var folded = run.Quote && !onlyQuote;
            if (folded) { h.Open(Tag.Details); h.Open(Tag.Summary); h.T("mail.quote"); h.Close(Tag.Summary); }
            Run(ref h, run);
            if (folded) h.Close(Tag.Details);
        }
    }

    private static void Run(ref Html h, TextRun run)
    {
        h.Open(Tag.Div); h.Class("pre"u8); if (run.Quote) h.Class("muted"u8);
        var value = run.Text;
        var at = 0;
        foreach (Match m in Address().Matches(value))
        {
            var url = Trim(m.Value);
            if (url.Length <= "https://".Length || HasHiddenCharacter(url)) continue;
            h.Text(Shown.Of(value[at..m.Index]));
            h.Open(Tag.A); h.Set(Attr.Href, url); h.NewTab(); h.Text(url); h.Close(Tag.A);
            at = m.Index + url.Length;
        }
        h.Text(Shown.Of(value[at..]));
        h.Close(Tag.Div);
    }

    private static bool HasHiddenCharacter(string url)
    {
        foreach (var c in url)
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format) return true;
        return false;
    }

    /// <summary>Takes the marks of a sentence off the end of an address.</summary>
    private static string Trim(string url)
    {
        var end = url.Length;
        while (end > 0)
        {
            var c = url[end - 1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '"') { end--; continue; }
            if (c is ')' or ']' or '}' && Count(url.AsSpan(0, end), c) > Count(url.AsSpan(0, end), c == ')' ? '(' : c == ']' ? '[' : '{')) { end--; continue; }
            break;
        }
        return url[..end];
    }

    private static int Count(ReadOnlySpan<char> s, char c) { var n = 0; foreach (var x in s) if (x == c) n++; return n; }
}
