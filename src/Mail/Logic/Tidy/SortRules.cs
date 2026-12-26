using System.Text.RegularExpressions;

namespace Mail.Tidy;

/// <summary>
/// The plain rules of a look-through (DECISIONS 64), before the AI is asked: what a head says about money, which subjects carry a code, and which sender domains are networks. Words only, German and English. They err on the side of
/// keeping: a doubt about a bill keeps the mail, a word about a backup or a voucher makes it no old code.
/// </summary>
public static partial class SortRules
{
    /// <summary>The values of <c>mail_header.bill</c>.</summary>
    public const int NoMoney = 0, Open = 1, Paid = 2;

    // money still asked for, also in words that would otherwise read as paid ("wird abgebucht", "not paid")
    [GeneratedRegex(@"mahnung|zahlungserinnerung|payment reminder|payment (is )?due|amount due|over ?due|überfällig|fällig|zahlbar|unbezahlt|\bunpaid\b|noch offen|bitte ([^ ]+ ){0,3}(überweisen|bezahlen|zahlen|begleichen)|please pay|(\bnicht|\bnot|\bwird|\bwerden|\bwill be|\bhas not been|\bbitte) ([^ ]+ ){0,4}(bezahlt|abgebucht|eingezogen|beglichen|paid|debited|charged)\b")]
    private static partial Regex Demand();

    [GeneratedRegex(@"\b(bezahlt|abgebucht|beglichen|eingezogen|paid|debited|zahlung erhalten|zahlungseingang|zahlung eingegangen|wurde belastet|payment received|payment successful|quittung|receipt)\b")]
    private static partial Regex Settled();

    [GeneratedRegex(@"rechnung|invoice|abrechnung|beitragsbescheid|abschlag|\bbill(ing)?\b")]
    private static partial Regex Bill();

    /// <summary>What the subject and the first words say about money: <see cref="Open"/>, <see cref="Paid"/> or <see cref="NoMoney"/>. A bill without a word that it is paid is open.</summary>
    public static int Money(string subject, string snippet)
    {
        var text = string.Join(' ', (subject + " " + snippet).ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (Demand().IsMatch(text)) return Open;
        if (Settled().IsMatch(text)) return Paid;
        return Bill().IsMatch(text) ? Open : NoMoney;
    }

    [GeneratedRegex(@"\b(verification|security|confirmation|login|log-in|sign-?in|access) (code|passcode)\b|\bone[- ]time (code|passcode|password|pin)\b|\botp\b|\bis your ([a-z-]+ )?code\b|\byour ([a-z-]+ )?code is\b|bestätigungscode|sicherheitscode|verifizierungscode|verifikationscode|anmeldecode|login-?code|einmal(passwort|code|kennwort)|\b(dein|ihr) code lautet\b|\bcode lautet\b|\b(m|sms-)tan\b")]
    private static partial Regex Code();

    [GeneratedRegex(@"recovery|backup|wiederherstell|gutschein|rabatt|discount|voucher|promo|coupon|lizenz|licen[cs]e|geschenk|\bgift|aktivierungs|activation|freischalt|zugangscode|türcode|abhol|pick-?up|buchungscode|booking code|conduct")]
    private static partial Regex NotACode();

    /// <summary>Whether the subject is that of a one-time code. Recovery codes and vouchers are none.</summary>
    public static bool IsCode(string subject)
    {
        var text = subject.ToLowerInvariant();
        return Code().IsMatch(text) && !NotACode().IsMatch(text);
    }

    /// <summary>Whether the subject speaks of a code that is no old one-time code: a voucher, a licence, a door, a parcel to be collected.</summary>
    public static bool NoCode(string subject) => NotACode().IsMatch(subject.ToLowerInvariant());

    // stems without a word start match German compounds too ("Rücksendung", "Auslieferung"); English words from their start
    [GeneratedRegex(@"paket|sendung|liefer|versand|versend|zugestellt|bestell|termin|buchung|gebucht|reservier|rechnung|zahlung|bezahlt|abgebucht|abbuchung|betrag|erstatt|gutschrift|mahnung|quittung|\b(order|parcel|package|deliver|ship|appointment|booking|booked|reservation|invoice|bill|billing|payment|paid|refund|receipt|amount)|[€$£]\s?\d|\d\s?([€$£]|eur\b)")]
    private static partial Regex More();

    /// <summary>Whether a subject speaks of a parcel, an order, a delivery, an appointment or money (German and English): then the header alone does not make a mail a newsletter a rule may move.</summary>
    public static bool SpeaksOfMore(string subject) => More().IsMatch(subject.ToLowerInvariant());

    private static readonly string[] Networks =
    [
        "facebookmail.com", "linkedin.com", "xing.com", "instagram.com", "twitter.com", "x.com", "pinterest.com", "redditmail.com", "nextdoor.com", "nextdoor.de", "tiktok.com", "discord.com", "snapchat.com",
    ];

    /// <summary>Whether the address is at one of the well-known networks or below it.</summary>
    public static bool IsNetwork(string address)
    {
        var domain = address[(address.LastIndexOf('@') + 1)..];
        return address.Contains('@') && Networks.Any(n => domain == n || domain.EndsWith("." + n, StringComparison.Ordinal));
    }

    /// <summary>
    /// The group the rules give a sort, or null when they cannot say. A code before a network before the List-Unsubscribe mark (the narrower word wins). A sort that speaks of money, an order, a contract, an account or a
    /// meter (<see cref="MailSigns.NoNews"/>) is never a newsletter by the mark: the AI looks at it. What the mark alone made a newsletter is proposed only of a sender who sends news regularly (<see cref="LookSteps.Regular"/>).
    /// </summary>
    public static string? GroupOf(string sender, string subject, bool unsubscribable, int money) =>
        IsCode(subject) ? Groups.Codes
        : IsNetwork(sender) ? Groups.Networks
        : unsubscribable && money == NoMoney && (MailSigns.Of(subject, "") & MailSigns.NoNews) == 0 ? Groups.Newsletters
        : null;
}
