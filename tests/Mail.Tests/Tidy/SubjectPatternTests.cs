using Mail.Tidy;

namespace Mail.Tests.Tidy;

public sealed class SubjectPatternTests
{
    [Theory]
    [InlineData("Your order 123-4567890 has shipped", "your order has shipped")]
    [InlineData("Ihre Rechnung Nr. RE-2026/0815 vom 3. Dezember 2026", "ihre rechnung nr vom")]
    [InlineData("Sendung 4711 kommt am Montag, 14.12.", "sendung kommt am")]
    [InlineData("Your code is 884213", "your code is")]
    [InlineData("Dein Code: X7K9QP", "dein code")]
    [InlineData("NEU: 20% auf alles!!! Nur heute", "neu auf alles nur heute")]
    [InlineData("Sale-End: €5 bei www.example.com an me@example.com", "sale end bei an")]
    [InlineData("  Grüße   aus\tKöln  ", "grüße aus köln")]
    [InlineData("12345 2026-12-23", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void The_changing_parts_of_a_subject_are_out(string? subject, string pattern) => Assert.Equal(pattern, SubjectPattern.Of(subject));

    [Fact]
    public void Mails_of_one_kind_have_one_pattern() =>
        Assert.Equal(SubjectPattern.Of("Zugestellt: Sendung 4711 am 3. Mai"), SubjectPattern.Of("Zugestellt: Sendung 998877 am 14. Juni"));

    [Fact]
    public void A_pattern_is_at_most_sixty_characters_and_ends_without_a_blank()
    {
        var pattern = SubjectPattern.Of(string.Concat(Enumerable.Repeat("abcdefghi ", 20)));
        Assert.InRange(pattern.Length, 1, SubjectPattern.Most);
        Assert.Equal(pattern.TrimEnd(), pattern);
        Assert.Equal(SubjectPattern.Most, SubjectPattern.Of(new string('a', 200)).Length);
    }
}
