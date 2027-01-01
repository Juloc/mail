using System.Text.RegularExpressions;
using Mail.Tidy;

namespace Mail.Reading;

/// <summary>
/// The sign-in code of a mail (DECISIONS: a code as a key), from its subject and text. Words only: a number counts when words beside it name it as a code, or the subject does and it is the only number there can be.
/// Never an order, invoice, customer, phone or tracking number, a year, a date, an amount, a postcode or a discount code. In doubt there is none. The code is never logged and goes nowhere but onto the page.
/// </summary>
public static partial class SignInCode
{
    /// <summary>How long after a mail came in its code is offered.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const int MaxText = 6000, Window = 60;

    /// <summary>The code of a mail that came in at <paramref name="arrived"/>, or null: none, in doubt, or older than <see cref="Lifetime"/>.</summary>
    public static string? Of(string subject, string text, DateTimeOffset arrived, DateTimeOffset now) => now - arrived >= Lifetime ? null : Find(subject, text);

    /// <summary>The code as it is typed (two groups of digits joined), or null.</summary>
    public static string? Find(string subject, string text)
    {
        // a voucher, a licence, a door, a parcel to collect: the words Aufräumen already knows
        if (SortRules.NoCode(subject)) return null;
        if (text.Length > MaxText) text = text[..MaxText];
        var all = subject + "\n" + text;
        try
        {
            var subjectNames = SortRules.IsCode(subject) || Names(subject);
            HashSet<string> named = new(StringComparer.Ordinal), loose = new(StringComparer.Ordinal);
            foreach (Match m in Candidate().Matches(all))
            {
                var before = all[Math.Max(0, m.Index - Window)..m.Index];
                var after = all[(m.Index + m.Length)..Math.Min(all.Length, m.Index + m.Length + Window)];
                if (Never(m, before, after)) continue;
                var mixed = m.Groups["mixed"].Success;
                var value = m.Groups["two"].Success ? m.Value.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal) : m.Value;
                if (NamedBefore().IsMatch(before) && !Other().IsMatch(before) || NamedAfter().IsMatch(after) && !Other().IsMatch(after))
                {
                    // letters and digits: only when it stands alone behind the naming word or on a line of its own
                    if (!mixed || Directly().IsMatch(before) || Alone(all, m) || NamedAfter().IsMatch(after)) named.Add(value);
                }
                else if (subjectNames && !mixed) loose.Add(value);
            }
            // two numbers that could be it: none
            named.UnionWith(loose);
            return named.Count == 1 ? named.First() : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static bool Names(string subject) => NameWord().IsMatch(subject) && !Other().IsMatch(subject);

    private static bool Alone(string all, Match m)
    {
        var start = m.Index;
        while (start > 0 && all[start - 1] is ' ' or '\t') start--;
        var end = m.Index + m.Length;
        while (end < all.Length && all[end] is ' ' or '\t' or '\r' or '.') end++;
        return (start == 0 || all[start - 1] == '\n') && (end == all.Length || all[end] == '\n');
    }

    private static bool Never(Match m, string before, string after)
    {
        var v = m.Value;
        if (v.Length == 4 && int.TryParse(v, out var year) && year is >= 1900 and <= 2099) return true;
        if (NotBefore().IsMatch(before) || NotAfter().IsMatch(after)) return true;
        // a postcode: five digits and a place's name, unless the code's name stands right before
        return v.Length == 5 && Place().IsMatch(after) && !Directly().IsMatch(before);
    }

    // 4 to 8 digits, two groups of three or four, a letter prefix with digits ("G-482913"), or capitals and digits mixed; never part of a longer word, number, date, time, address or link
    [GeneratedRegex(@"(?<![\p{L}\p{N}_+#@/\\=&?%$€£.,:\-]|\p{N}[ \-])(?:(?<mixed>[A-Z]{1,3}-\d{4,8}|(?=[A-Z0-9]{0,7}\d)(?=[A-Z0-9]{0,7}[A-Z])[A-Z0-9]{5,8})|(?<two>\d{3}[ \-]\d{3}|\d{4}[ \-]\d{4})|\d{4,8})(?![\p{L}\p{N}_@/\\=&%\-]|[.,:]\p{N}| \p{N})", RegexOptions.None, 200)]
    private static partial Regex Candidate();

    // a word that names a code; inside a German compound too ("Bestätigungscode")
    private const string Word = @"(?:[\p{L}\-]*code|\bpin|\b(?:m|sms-)?tan|\botp|einmal(?:passwort|kennwort)|one[- ]time (?:password|pin)|\bverification|\bverifizierung)";

    [GeneratedRegex(Word + @"\b", RegexOptions.IgnoreCase, 200)]
    private static partial Regex NameWord();

    // "Ihr Code lautet: ", "verification code is ", with no other number between
    [GeneratedRegex(Word + @"\b[^\p{N}]{0,50}$", RegexOptions.IgnoreCase, 200)]
    private static partial Regex NamedBefore();

    // "Code: " right before
    [GeneratedRegex(Word + @"(?:\s+(?:is|ist|lautet))?\s*[:\-]?\s*$", RegexOptions.IgnoreCase, 200)]
    private static partial Regex Directly();

    // "482913 is your Example verification code", "482913 ist dein Code"
    [GeneratedRegex(@"^\s*(?:is|ist|lautet) (?:your|dein|deine|ihr|ihre|der|the)\b[^.\n\p{N}]{0,40}?" + Word + @"\b", RegexOptions.IgnoreCase, 200)]
    private static partial Regex NamedAfter();

    // codes of another kind
    [GeneratedRegex(@"post(?:al )?code|zip[ \-]?code|qr[ \-]?code|bar[ \-]?code|source ?code|country code|area code|conduct|(?:gutschein|rabatt|aktions|vorteils|spar|bonus|werbe|einladungs|empfehlungs|abhol|buchungs|zugangs|tür|aktivierungs|freischalt|sendungs|fehler)[ \-]?code|(?:discount|promo|coupon|voucher|referral|invite|booking|error|activation|recovery|backup|tracking) code|wiederherstellungs|recovery|rabatt|discount|gutschein", RegexOptions.IgnoreCase, 200)]
    private static partial Regex Other();

    // the number is said to be something else, or an amount stands before it
    [GeneratedRegex(@"(?:(?:bestell|auftrags|rechnungs|kunden|vertrags|sendungs|vorgangs|referenz|ticket|telefon|artikel|buchungs|konto|mitglieds)[ \-]?(?:nummer|nr\.?|id)?|\b(?:order|invoice|customer|account|tracking|reference|ticket|booking|case|member|phone|tel|fon|fax|hotline|mobil|plz|iban|nr|no)\b\.?(?: ?(?:number|no\.?|id))?)\s*(?:is|ist|lautet)?\s*[:#]?\s*$|(?:[€$£]|\bEUR|\bUSD|\bCHF)\s*$|\b(?:januar|februar|märz|april|mai|juni|juli|august|september|oktober|november|dezember|january|february|march|may|june|july|october|december)\s*$", RegexOptions.IgnoreCase, 200)]
    private static partial Regex NotBefore();

    [GeneratedRegex(@"^\s*(?:[€$£%]|(?:EUR|USD|CHF|Euro|Uhr|Punkte|points|kWh|km|MB|GB)\b)", RegexOptions.IgnoreCase, 200)]
    private static partial Regex NotAfter();

    [GeneratedRegex(@"^ [A-ZÄÖÜ]\p{Ll}+", RegexOptions.None, 200)]
    private static partial Regex Place();
}
