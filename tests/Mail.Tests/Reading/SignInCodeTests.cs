using Mail.Reading;

namespace Mail.Tests.Reading;

/// <summary>Made-up mails in the style of the common senders.</summary>
public sealed class SignInCodeTests
{
    [Theory]
    [InlineData("482913 is your Example verification code", "", "482913")]
    [InlineData("Your verification code", "Your verification code is 482913. It expires in 10 minutes.", "482913")]
    [InlineData("G-482913 is your verification code", "", "G-482913")]
    [InlineData("Sign in to Example", "Use this code to finish signing in:\n\n482 913\n\nIf you did not ask, ignore this.", "482913")]
    [InlineData("Dein Einmalcode", "Hallo, dein Einmalcode lautet 482-913. Er gilt 15 Minuten.", "482913")]
    [InlineData("Ihr Bestätigungscode", "Bitte geben Sie den folgenden Code ein: 4829", "4829")]
    [InlineData("Sicherheitscode für dein Konto", "Sicherheitscode: 48291377", "48291377")]
    [InlineData("Anmeldung bei Beispiel", "Dein Anmeldecode: 59302", "59302")]
    [InlineData("Your one-time passcode", "Your one-time passcode is 7KQ9XZ", "7KQ9XZ")]
    [InlineData("Login code", "Here is your login code\n\nK7P2QD\n\nIt works once.", "K7P2QD")]
    [InlineData("Ihre TAN", "Ihre mTAN: 604118 für die Anmeldung", "604118")]
    [InlineData("Your PIN", "Your PIN is 7301", "7301")]
    [InlineData("Bestätigungscode", "Gib diese Zahl ein, um dich anzumelden.\n\n318204", "318204")]
    [InlineData("Your sign-in code", "Hi Sam,\n\n 90 seconds left.\n 551208", "551208")]
    [InlineData("Neue Anmeldung", "Dein Verifizierungscode lautet 771 204.", "771204")]
    [InlineData("Code", "552901 ist dein Code für Beispiel", "552901")]
    [InlineData("Verify your email", "Verification code: 114477 Example Inc, Main Street", "114477")]
    public void Finds(string subject, string text, string code) => Assert.Equal(code, SignInCode.Find(subject, text));

    [Theory]
    [InlineData("Ihre Bestellung 482913", "Danke für Ihre Bestellung.")]
    [InlineData("Order confirmation", "Your order number: 482913. Use the code at checkout next time.")]
    [InlineData("Ihr Sicherheitscode", "Ihre Kundennummer: 482913")]
    [InlineData("Rechnung", "Rechnungsnummer 20934811, Betrag 49,90 EUR")]
    [InlineData("Your verification code", "Call us: phone 5551234")]
    [InlineData("Dein Code", "Ruf an: Tel. 030 123456")]
    [InlineData("Your security code", "Valid since 2027. Regards")]
    [InlineData("Bestätigungscode", "Gesendet am 12.01.2027 um 10:30 Uhr")]
    [InlineData("Dein Code", "Du bekommst 5000 Punkte gutgeschrieben")]
    [InlineData("Verification code", "Amount: $ 482913")]
    [InlineData("Verification code", "Total 4829 EUR")]
    [InlineData("Sicherheitscode", "Beispiel GmbH, Hauptstr. 1, 10115 Berlin")]
    [InlineData("Dein Paket ist unterwegs", "Sendungsnummer 00340434161, Abholcode 4829")]
    [InlineData("20% Rabatt nur heute", "Dein Code: 482913")]
    [InlineData("Neu im Shop", "Nutze den Rabattcode SAVE2027 bis Sonntag")]
    [InlineData("News", "Use promo code SPRING25 today")]
    [InlineData("Your discount", "Your coupon code is 482913")]
    [InlineData("Dein Gutschein", "Dein Code: ABCD12")]
    [InlineData("Meeting", "Let us meet at 1430 in room 20488")]
    [InlineData("Your code", "Use 482913 or 771204")]
    [InlineData("Your code", "Code: 482913 Code: 771204")]
    [InlineData("Verification", "See https://example.com/verify?code=482913")]
    [InlineData("Verification code", "Write to team482913@example.com")]
    [InlineData("Your verification code", "It was sent by SMS.")]
    [InlineData("Backup codes", "Your recovery code: 48291377")]
    [InlineData("Ticket 88213 updated", "We changed your ticket.")]
    [InlineData("Code of Conduct 482913", "Please read.")]
    [InlineData("Your tracking code", "JD014600 is on its way, tracking code 00340434")]
    public void Finds_none(string subject, string text) => Assert.Null(SignInCode.Find(subject, text));

    [Fact]
    public void A_code_is_offered_for_a_day()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("482913", SignInCode.Of("Your code is 482913", "", now.AddHours(-23), now));
        Assert.Null(SignInCode.Of("Your code is 482913", "", now.AddHours(-24), now));
    }
}
