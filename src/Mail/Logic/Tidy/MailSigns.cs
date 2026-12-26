using System.Text.RegularExpressions;

namespace Mail.Tidy;

/// <summary>
/// What the words of ONE mail (subject and first words) say about the groups (DECISIONS 66). A sort is judged once, by a rule or by the AI, but a mail is only in a group when its own words allow it, so neither a List-Unsubscribe link nor
/// a wrong answer of the AI puts an order, a contract, a meter, an account or a security notice among the newsletters. Words only, German and English; they err on the side of keeping: a doubt means the mail is not proposed.
/// </summary>
public static partial class MailSigns
{
    /// <summary>The bits of <c>mail_header.signs</c>.</summary>
    public const int NoNews = 1, NoOffer = 2, Arrived = 4, OnTheWay = 8, Code = 16, NoNetwork = 32, Review = 64, Appointment = 128;

    public static int Of(string subject, string snippet)
    {
        var head = Flat(subject);
        var text = Flat(subject + " " + snippet);
        var signs = 0;
        var personal = Account().IsMatch(head) || Confirms().IsMatch(text);
        if (personal || SortRules.SpeaksOfMore(subject)) signs |= NoNews;
        if (personal || Order().IsMatch(head) || Lasting().IsMatch(text)) signs |= NoOffer;
        if (Shipping().IsMatch(text) && !NoShipping().IsMatch(text)) signs |= Delivered().IsMatch(text) && !Pending().IsMatch(text) ? Arrived : OnTheWay;
        if ((SortRules.IsCode(subject) || CodeWord().IsMatch(text)) && !SortRules.NoCode(subject) && !Lasting().IsMatch(text) && !Security().IsMatch(head)) signs |= Code;
        if (Security().IsMatch(head) || Access().IsMatch(head)) signs |= NoNetwork;
        if (Rating().IsMatch(text) && !Security().IsMatch(head)) signs |= Review;
        if (Date().IsMatch(text) && !Security().IsMatch(head)) signs |= Appointment;
        return signs;
    }

    private static string Flat(string s) => string.Join(' ', s.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // an account, a contract, a meter, a policy, papers: something between the person and the sender
    [GeneratedRegex(@"konto|passwort|kennwort|zugang|anmeld|abmeld|registrier|einlogg|eingeloggt|sicherheit|verifizier|bestätig|aktivier|freischalt|vertrag|verträg|zähler|ables(e|ung)|tarif|kündig|widerruf|versicher|steuer|bescheid|bedingungen|\bagb\b|datenschutz|willkommen|kundenportal|kundennummer|antrag|auftrag|ticket|anfrage|support|garantie|rückruf|umzug|adresse|lastschrift|\bsepa\b|mandat|bewerbung|unterlagen|dokument|mitgliedschaft|beitrags|jahresbeitrag|guthaben|\babo\b|abonnement|verlänger|einwilligung|zustimm|\b(account|password|sign[- ]?in|signed in|log[- ]?in|logged in|security|verif|confirm|activat|contract|policy|policies|terms|privacy|welcome|subscription|renew|meter|insurance|tax|request|document|warranty|recall|statement|trial)")]
    private static partial Regex Account();

    // the sender answers something the person did
    [GeneratedRegex(@"\b(danke|dank) für (ihre|deine|eure|die) ([^ ]+ ){0,2}(bestellung|anmeldung|registrierung|anfrage|nachricht|buchung|zahlung|mitteilung|meldung|teilnahme|einkauf)|haben wir ([^ ]+ ){0,5}erhalten|wir haben ([^ ]+ ){0,6}(erhalten|bearbeitet|aufgenommen|gespeichert|geändert|aktualisiert)|bei uns eingegangen|bitte bestätig|hiermit bestätig|wir bestätigen|wurden? ([^ ]+ ){0,3}(geändert|angelegt|erstellt|aktiviert|gesperrt|gelöscht|aktualisiert)|\bthank you for (your )?(order|registering|signing up|subscri|request|payment|booking|purchase)|we('ve| have)? received your|has been (received|changed|created|updated|activated|confirmed|locked)|please confirm|confirm your|\byour (order|account|password|subscription) (has|was|is)\b")]
    private static partial Regex Confirms();

    // an order, a booking or money, in words an offer does not use ("Versandkostenfrei bis Sonntag" is an offer)
    [GeneratedRegex(@"\b(ihre|deine|eure) ([^ ]+ )?(bestellung|buchung|reservierung|lieferung|sendung|retoure|reise)|bestell(nummer|status)|bestellung (nr|#|\d|storniert|eingegangen|erhalten|versendet)|retoure|rücksend|erstatt|gutschrift|rechnung|mahnung|quittung|zahlung|termin|\b(your (order|booking|parcel|package|delivery|trip)|order (confirmation|no|number|#)|invoice|refund|receipt|payment)")]
    private static partial Regex Order();

    // worth money or needed again: never an expired offer or an old code
    [GeneratedRegex(@"geschenkgutschein|geschenkkarte|wertgutschein|gutscheinkarte|guthaben|gift ?card|recovery code|backup[- ]?code|wiederherstellungscode|lizenz|licen[cs]e key|product key|produktschlüssel")]
    private static partial Regex Lasting();

    [GeneratedRegex(@"paket|sendung|liefer|versand|versend|zugestellt|zustell|\b(parcel|package|deliver|shipped|shipment|shipping)")]
    private static partial Regex Shipping();

    // an order alone, something sent back, money or customs: not a parcel that came
    [GeneratedRegex(@"bestellbestätig|auftragsbestätig|bestellung ([^ ]+ ){0,3}(eingegangen|erhalten)|order confirmation|order ([^ ]+ ){0,3}(received|confirmed)|für (ihre|deine) bestellung|thank you for your order|rücksend|retour|erstatt|rechnung|\b(return|refund|invoice|customs)|\bzoll|nachnahme")]
    private static partial Regex NoShipping();

    [GeneratedRegex(@"zugestellt|geliefert|angekommen|abgegeben|abgeholt|übergeben|\b(delivered|arrived|collected|picked up)\b")]
    private static partial Regex Delivered();

    // "will be delivered", "could not be delivered", "ready to be collected"
    [GeneratedRegex(@"\b(wird|werden|konnten?|kann|nicht|noch|voraussichtlich|unterwegs|morgen|bald|demnächst|geplant|abholbereit|bereit)\b|versuch|verpasst|unzustellbar|\b(will|could|couldn|cannot|can|not|failed|attempt|missed|expected|scheduled|soon|ready|out for)\b|on (its|the) way|to be delivered")]
    private static partial Regex Pending();

    [GeneratedRegex(@"\b[a-zäöüß-]*code\b|\b[a-z-]*tan\b:?|\bpin\b|einmal(passwort|kennwort)|one-?time|\botp\b")]
    private static partial Regex CodeWord();

    [GeneratedRegex(@"bewert|zufrieden|feedback|meinung|umfrage|weiterempfehl|sterne|wie war|\b(review|rate|rating|survey|how was|how did|stars|opinion|recommend)")]
    private static partial Regex Rating();

    [GeneratedRegex(@"termin|buchung|gebucht|reservier|reise|flug|bahnfahrt|\bfahrt|check-?in|erinnerung|einladung|veranstaltung|ticket|webinar|\b(appointment|booking|booked|reservation|trip|flight|reminder|invitation|event|itinerary)")]
    private static partial Regex Date();

    // a word about the account's safety is kept, also beside a code
    [GeneratedRegex(@"(passwort|kennwort) (wurde|geändert|zurück)|neue[rs]? ([^ ]+ )?(anmeldung|login|gerät|zugriff)|sicherheits(hinweis|warnung|meldung)|verdächtig|ungewöhnlich|new (sign-?in|log-?in|device)|security (alert|notice)|password (was|has|reset|changed)|unusual|suspicious")]
    private static partial Regex Security();

    [GeneratedRegex(@"konto|passwort|kennwort|sicherheit|verifizier|bestätig|anmeld|\b(account|password|security|verif|confirm|log-?in|sign-?in)")]
    private static partial Regex Access();
}
