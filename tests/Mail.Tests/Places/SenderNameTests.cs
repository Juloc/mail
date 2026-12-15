using Mail.Places;

namespace Mail.Tests.Places;

public sealed class SenderNameTests
{
    [Theory]
    [InlineData("Lena Muster <lena@example.com>", "Lena Muster")]
    [InlineData("\"Muster, Lena\" <lena@example.com>", "Muster, Lena")]
    [InlineData("lena@example.com", "lena@example.com")]
    [InlineData("", "")]
    [InlineData("<x@example.com>", "x@example.com")]
    [InlineData("  \"Lena\"  <lena@example.com> ", "Lena")]
    public void Shows_the_name_or_the_address(string from, string expected) => Assert.Equal(expected, SenderName.Of(from));
}
