using Base.Data;
using Mail.Tidy;

namespace Mail.Tests.Tidy;

/// <summary>What the words of one mail say about the groups (DECISIONS 66). Every mail here is made up.</summary>
public sealed class MailSignsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool Has(string subject, string snippet, int sign) => (MailSigns.Of(subject, snippet) & sign) != 0;

    [Theory]
    [InlineData("Bestellbestätigung 4711", "")]
    [InlineData("Ihre Bestellung bei Beispiel", "")]
    [InlineData("Ihren Zählerstand haben wir erhalten", "")]
    [InlineData("Bitte Zählerstand ablesen", "")]
    [InlineData("Anmeldung im Online-Kundenportal", "")]
    [InlineData("Bitte bestätigen Sie Ihre Newsletter-Anmeldung", "")]
    [InlineData("Willkommen bei Beispiel", "")]
    [InlineData("Ihr Vertrag wird verlängert", "")]
    [InlineData("Ihre Kündigung", "")]
    [InlineData("Neuer Tarif ab Januar", "")]
    [InlineData("Änderung unserer Nutzungsbedingungen", "")]
    [InlineData("Ihr Passwort wurde geändert", "")]
    [InlineData("Neue Anmeldung bei deinem Konto", "")]
    [InlineData("Sicherheitshinweis", "")]
    [InlineData("Please confirm your subscription", "")]
    [InlineData("Welcome to Example", "")]
    [InlineData("Your account statement is ready", "")]
    [InlineData("New sign-in to your account", "")]
    [InlineData("Hallo Alex", "Vielen Dank für Ihre Anfrage, wir melden uns.")]
    [InlineData("Neues von Beispiel", "Ihre Angaben haben wir erhalten und geprüft.")]
    [InlineData("Good news", "We have received your message.")]
    public void Orders_contracts_meters_accounts_and_security_are_never_news_nor_an_offer(string subject, string snippet)
    {
        Assert.True(Has(subject, snippet, MailSigns.NoNews));
        Assert.True(Has(subject, snippet, MailSigns.NoOffer));
    }

    [Theory]
    [InlineData("Neu im Shop: Winterjacken", "Diese Woche für dich ausgesucht.")]
    [InlineData("Weekly news", "What happened this week. Unsubscribe any time.")]
    [InlineData("Das Magazin im Dezember", "Du bekommst diese Mail, weil du unseren Newsletter liest.")]
    public void News_may_be_news(string subject, string snippet) => Assert.False(Has(subject, snippet, MailSigns.NoNews));

    [Theory]
    [InlineData("Angebote KW 46", "Gültig bis 14. November.", false)]
    [InlineData("20 % auf alles, nur bis Sonntag", "Versandkostenfrei ab 20 €.", false)]
    [InlineData("Dein Geschenkgutschein über 50 €", "", true)]
    [InlineData("Noch 12 € Guthaben", "", true)]
    [InlineData("Deine Rechnung zum Angebot", "", true)]
    public void An_offer_is_no_gift_card_and_no_bill(string subject, string snippet, bool no) => Assert.Equal(no, Has(subject, snippet, MailSigns.NoOffer));

    [Theory]
    [InlineData("Zugestellt: Sendung 4711", "Heute um 11:42 Uhr, Haustür.", MailSigns.Arrived)]
    [InlineData("Dein Paket ist angekommen", "", MailSigns.Arrived)]
    [InlineData("Your parcel was delivered", "", MailSigns.Arrived)]
    [InlineData("Deine Sendung ist unterwegs", "", MailSigns.OnTheWay)]
    [InlineData("Ihr Paket wird heute zugestellt", "", MailSigns.OnTheWay)]
    [InlineData("Paket konnte nicht zugestellt werden", "", MailSigns.OnTheWay)]
    [InlineData("Your package will be delivered tomorrow", "", MailSigns.OnTheWay)]
    [InlineData("Out for delivery", "", MailSigns.OnTheWay)]
    [InlineData("Bestellbestätigung", "Lieferung in drei Tagen.", 0)]
    [InlineData("Deine Rücksendung ist angekommen", "Die Erstattung folgt.", 0)]
    [InlineData("Neues vom Verein", "", 0)]
    public void Only_a_mail_that_says_so_is_a_parcel_that_came(string subject, string snippet, int sign) =>
        Assert.Equal(sign, MailSigns.Of(subject, snippet) & (MailSigns.Arrived | MailSigns.OnTheWay));

    [Theory]
    [InlineData("Dein Code: 100234", "Gilt 10 Minuten.", true)]
    [InlineData("Ihr Bestätigungscode", "", true)]
    [InlineData("Anmeldung", "Dein Einmalpasswort: 100234", true)]
    [InlineData("Neue Anmeldung auf einem Gerät", "Warst du das nicht, ändere dein Passwort. Code of conduct", false)]
    [InlineData("Ihr Passwort wurde geändert", "Mit dem Code 1234 rückgängig machen.", false)]
    [InlineData("Dein Gutscheincode", "", false)]
    [InlineData("Ihr Lizenzcode", "", false)]
    [InlineData("Backup codes", "", false)]
    [InlineData("Der Türcode der Ferienwohnung", "", false)]
    [InlineData("Neues vom Verein", "", false)]
    public void Only_a_one_time_code_is_an_old_code(string subject, string snippet, bool code) => Assert.Equal(code, Has(subject, snippet, MailSigns.Code));

    /// <summary>Everything wrong at once: each of these mails has a link to unsubscribe, its sender writes often, and the AI names the wrong group for every one.</summary>
    [Fact]
    public async Task Neither_the_link_to_unsubscribe_nor_the_AI_puts_a_mail_worth_keeping_into_a_group()
    {
        await using var k = await GroupKit.StartAsync();
        const string Works = "Stadtwerke Beispiel <service@example.org>", Shop = "Shop <shop@example.com>", Courier = "Courier <track@example.net>";
        string[] keep = ["Bestellbestätigung", "Ihren Zählerstand haben wir erhalten", "Anmeldung im Online Kundenportal", "Bitte bestätigen Sie Ihre Newsletter-Anmeldung", "Ihr Vertrag", "Neue Anmeldung bei deinem Konto"];
        foreach (var subject in keep) await k.AddAsync(Works, subject, unsubscribable: true);
        await k.AddAsync(Shop, "Neu im Shop", unsubscribable: true);
        foreach (var wrong in Groups.All)
        {
            await k.Data.Write.ExecAsync("delete from mail_sort", Ct);
            await k.Data.Write.ExecAsync("delete from mail_look_call", Ct);
            k.Ai.Choose = s => s == "Neu im Shop" || s.StartsWith("Bulletin", StringComparison.Ordinal) ? Groups.Newsletters : wrong;
            await k.LookAsync();
            Assert.Equal(["Neu im Shop"], (await k.ProposedAsync()).SelectMany(g => g.Value));
        }

        // a parcel on its way and an offer are old only after 60 days
        await k.Data.Write.ExecAsync("delete from mail_look_call", Ct);
        await k.AddAsync(Courier, "Sendung unterwegs", days: 30);
        await k.AddAsync(Courier, "Paket ist unterwegs zu dir", days: 70);
        await k.AddAsync(Courier, "Paket zugestellt", days: 20);
        await k.AddAsync(Shop, "Nur bis Sonntag: alles reduziert", days: 30);
        await k.AddAsync(Shop, "Letzte Chance im Herbst", days: 70);
        k.Ai.Choose = s => s.Contains("Paket") || s.Contains("Sendung") ? Groups.Parcels : s.Contains("reduziert") || s.Contains("Chance") ? Groups.Offers : Groups.Nothing;
        await k.LookAsync();
        var found = await k.ProposedAsync();
        Assert.Equal(["Paket ist unterwegs zu dir", "Paket zugestellt"], found[Groups.Parcels].Order(StringComparer.Ordinal));
        Assert.Equal(["Letzte Chance im Herbst"], found[Groups.Offers]);
    }

    [Fact]
    public async Task The_link_to_unsubscribe_alone_makes_no_newsletter_of_a_sender_who_seldom_sends_news()
    {
        await using var k = await GroupKit.StartAsync();
        const string Seldom = "Praxis Beispiel <praxis@example.org>", Mixed = "Werke <werke@example.org>";
        await k.AddAsync(Seldom, "Wir ziehen in neue Räume", unsubscribable: true, regular: false);
        foreach (var s in new[] { "Aktuelles a", "Aktuelles b", "Aktuelles c", "Ihr Vertrag", "Ihr Zählerstand" }) await k.AddAsync(Mixed, s, unsubscribable: true, regular: false);
        await k.LookAsync();
        Assert.Empty(await k.ProposedAsync());
        Assert.Contains("Wir ziehen in neue Räume", k.Ai.Asked);          // the AI may still say what it is
    }
}
