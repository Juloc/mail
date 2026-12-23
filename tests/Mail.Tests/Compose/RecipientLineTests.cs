using Mail.Compose;

namespace Mail.Tests.Compose;

/// <summary>A line of recipients never loses one without a word, and never gains one. Made-up addresses only (SEC-06).</summary>
public sealed class RecipientLineTests
{
    private static bool Sends(string line) => ComposeChecks.Check(new ComposeInput(ComposeChecks.Split(line), [], [], "s", "t", null, []), requireTo: true).Ok;

    [Theory]
    [InlineData("max@example.com Lena Muster <lena@example.com>")]
    [InlineData("max@example.com <lena@example.com>")]
    [InlineData("\"max@example.com\" <lena@example.com>")]
    [InlineData("Lena Muster <lena@example.com> max@example.com Eva <eva@example.com>")]
    public void An_address_in_front_of_a_name_is_refused_or_kept_as_a_recipient_of_its_own(string line)
    {
        var read = ComposeChecks.Split(line);
        var goes = read.Select(ComposeChecks.AddressOf).ToList();
        Assert.True(!Sends(line) || goes.Contains("max@example.com") && goes.Contains("lena@example.com"), string.Join(" | ", read));
    }

    [Fact]
    public void Names_and_bare_addresses_with_commas_still_send()
    {
        Assert.True(Sends("max@example.com, Lena Muster <lena@example.com>"));
        Assert.Equal(["max@example.com", "lena@example.com"], ComposeChecks.Split("max@example.com, Lena Muster <lena@example.com>").Select(ComposeChecks.AddressOf));
    }
}
