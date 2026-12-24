using Mail.Inbox;
using Mail.Places;
using Mail.Reading;

namespace Mail.Tests.Places;

/// <summary>The rules of the left column and the opened mail that need no database: the quiet line, the day headings, where a mail stands among the rows, and which words the arrangement knows. Made-up names only (SEC-06).</summary>
public sealed class ColumnRulesTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static DateTimeOffset At(int day, int hour) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_quiet_line_says_only_what_is_not_plain()
    {
        (string, string)[] inbox = [("inbox", "Inbox")];
        Assert.Empty(EntryFacts.Of(1, 1, "Privat", inbox, inInbox: true));
        Assert.Equal([new EntryFacts.Fact(Count: 4), new EntryFacts.Fact(Name: "Privat")], EntryFacts.Of(4, 3, "Privat", inbox, inInbox: true));
        Assert.Equal([new EntryFacts.Fact(Count: 2)], EntryFacts.Of(2, 1, "Privat", inbox, inInbox: true));
        Assert.Equal([new EntryFacts.Fact(Name: "Arbeit"), new EntryFacts.Fact(Role: "label", Name: "Reisen")], EntryFacts.Of(1, 2, "Arbeit", [("label", "Reisen")], inInbox: false));
        Assert.Equal([new EntryFacts.Fact(Role: "trash", Name: "Papierkorb")], EntryFacts.Of(1, 1, "Privat", [("trash", "Papierkorb")], inInbox: false));
    }

    [Theory]
    [InlineData(24, 1, DayGroup.Today)]
    [InlineData(25, 1, DayGroup.Today)]              // dated ahead
    [InlineData(23, 23, DayGroup.Today)]             // 00:00 in Berlin is the 24th already
    [InlineData(23, 22, DayGroup.Yesterday)]
    [InlineData(22, 12, DayGroup.Week)]
    [InlineData(18, 12, DayGroup.Week)]
    [InlineData(17, 12, DayGroup.Older)]
    public void A_mail_stands_under_the_day_of_the_persons_zone(int day, int hour, string heading) =>
        Assert.Equal(heading, DayGroup.Key(At(day, hour), At(24, 12), Berlin));

    [Fact]
    public void The_opened_mail_is_found_by_account_and_id()
    {
        var (mine, other) = (Guid.NewGuid(), Guid.NewGuid());
        MailRow Row(Guid account, string id) => new("INBOX", 1, "a@example.com", "s", At(1, 1), "", true, false, false, account, "", id);
        MailRow[] rows = [Row(mine, "one"), Row(other, "two"), Row(mine, "two")];
        Assert.Equal(2, RowPlace.Of(rows, mine, "two"));
        Assert.Equal(-1, RowPlace.Of(rows, other, "one"));
    }

    [Theory]
    [InlineData("right", true)]
    [InlineData("below", true)]
    [InlineData("off", true)]
    [InlineData("left", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_three_words_are_an_arrangement(string? word, bool known)
    {
        Assert.Equal(known, Arrangement.Known(word));
        Assert.Equal(known ? word : "right", Arrangement.Of(word));
    }

    [Fact]
    public void Nothing_is_stored_for_a_browser_that_loads_ahead_or_for_another_site()
    {
        Assert.True(Arrangement.MayStore(null, null, "same-origin"));
        Assert.True(Arrangement.MayStore(null, null, "none"));
        Assert.True(Arrangement.MayStore(null, null, null));
        Assert.False(Arrangement.MayStore("prefetch", null, "same-origin"));
        Assert.False(Arrangement.MayStore("prefetch;prerender", null, null));
        Assert.False(Arrangement.MayStore(null, "prefetch", null));
        Assert.False(Arrangement.MayStore(null, null, "cross-site"));
        Assert.False(Arrangement.MayStore(null, null, "same-site"));
    }
}
