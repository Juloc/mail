using Mail.Tidy;

namespace Mail.Tests.Tidy;

public sealed class SortRulesTests
{
    [Theory]
    [InlineData("Ihre Rechnung November", "Bitte überweisen Sie 40 Euro bis Freitag.", SortRules.Open)]
    [InlineData("Ihre Rechnung November", "Anbei Ihre Rechnung.", SortRules.Open)]
    [InlineData("Ihre Rechnung November", "Der Betrag wird am 3. Dezember abgebucht.", SortRules.Open)]
    [InlineData("Zahlungserinnerung", "Ihre Zahlung ist überfällig.", SortRules.Open)]
    [InlineData("Invoice 12", "This invoice is not yet paid.", SortRules.Open)]
    [InlineData("Invoice 12", "Unpaid invoice.", SortRules.Open)]
    [InlineData("Your invoice", "Payment due 1 May.", SortRules.Open)]
    [InlineData("Ihre Abrechnung", "48,20 €, abgebucht am 3. Dezember.", SortRules.Paid)]
    [InlineData("Invoice 12", "Thank you, payment received.", SortRules.Paid)]
    [InlineData("Your receipt", "You paid 12 EUR.", SortRules.Paid)]
    [InlineData("Neu im Shop", "Die neue Auswahl ist da.", SortRules.NoMoney)]
    public void A_bill_without_a_word_that_it_is_paid_is_open(string subject, string snippet, int money) => Assert.Equal(money, SortRules.Money(subject, snippet));

    [Theory]
    [InlineData("Ihr Bestätigungscode", true)]
    [InlineData("884213 is your verification code", true)]
    [InlineData("Your login code", true)]
    [InlineData("Einmalpasswort für die Anmeldung", true)]
    [InlineData("Dein Code lautet 4711", true)]
    [InlineData("Ihr Gutscheincode", false)]
    [InlineData("Your discount code is here", false)]
    [InlineData("Your recovery codes: keep this security code safe", false)]
    [InlineData("Code of conduct", false)]
    [InlineData("Wanda schreibt", false)]
    public void Old_codes_are_found_by_words_in_the_subject(string subject, bool code) => Assert.Equal(code, SortRules.IsCode(subject));

    [Theory]
    [InlineData("notification@facebookmail.com", true)]
    [InlineData("messages-noreply@linkedin.com", true)]
    [InlineData("no-reply@e.linkedin.com", true)]
    [InlineData("someone@notlinkedin.com", false)]
    [InlineData("someone@linkedin.com.example.com", false)]
    [InlineData("linkedin.com", false)]
    public void Networks_are_a_short_list_of_well_known_domains(string address, bool network) => Assert.Equal(network, SortRules.IsNetwork(address));
}
