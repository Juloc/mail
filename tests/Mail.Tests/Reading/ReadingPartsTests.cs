using Mail.Reading;
using Mail.Tests.Compose;

namespace Mail.Tests.Reading;

/// <summary>The parts of reading that need no app: cutting quotes, choosing text or frame, the conversation's mails and the store of HTML in memory.</summary>
public sealed class ReadingPartsTests
{
    private static (bool, string)[] Runs(string text) => [.. QuoteSplit.Split(text).Select(r => (r.Quote, r.Text))];

    [Fact]
    public void Quoted_lines_and_the_line_that_introduces_them_are_one_quote()
    {
        Assert.Equal([(false, "Hello\nworld")], Runs("Hello\r\nworld\r\n"));
        Assert.Equal([(false, "Gern."), (true, "Am 21.12.2026 um 09:12 schrieb Alex <alex@example.com>:\n> Welcher Tag?")], Runs("Gern.\n\nAm 21.12.2026 um 09:12 schrieb Alex <alex@example.com>:\n> Welcher Tag?"));
        Assert.Equal([(false, "Yes."), (true, "On Mon, Dec 21, 2026 Alex <alex@example.com> wrote:\n\n> one\n\n> two")], Runs("Yes.\nOn Mon, Dec 21, 2026 Alex <alex@example.com> wrote:\n\n> one\n\n> two"));
        Assert.Equal([(false, "Yes."), (true, "On Mon, Dec 21, 2026 Alex <alex@example.com>\nwrote:\n> one")], Runs("Yes.\nOn Mon, Dec 21, 2026 Alex <alex@example.com>\nwrote:\n> one"));
        Assert.Equal([(false, "Gern."), (true, "Am Mo., 21. Dez. 2026 um 09:12 Uhr schrieb Alex\n<alex@example.com>:\n> eins")], Runs("Gern.\nAm Mo., 21. Dez. 2026 um 09:12 Uhr schrieb Alex\n<alex@example.com>:\n> eins"));
        // answers between the lines of a quote stay what was written
        Assert.Equal([(true, "> first?"), (false, "Yes."), (true, "> second?"), (false, "No.")], Runs("> first?\nYes.\n> second?\nNo."));
        // a sentence that ends with a colon is not an introduction
        Assert.Equal([(false, "On Friday we meet. The list:"), (true, "> one")], Runs("On Friday we meet. The list:\n> one"));
        Assert.Equal([(true, "> only a quote\n>> deeper")], Runs("> only a quote\n>> deeper\n"));
        Assert.Empty(Runs("\n\n"));
    }

    [Theory]
    [InlineData("text", null, false)]
    [InlineData("text", "<div dir=\"ltr\">text<br></div>", false)]
    [InlineData("text", "<table><tr><td>x</td></tr></table>", true)]
    [InlineData("text", "<p><IMG src=x></p>", true)]
    [InlineData("text", "<style>p{}</style><p>x</p>", true)]
    [InlineData(null, "<p>only html</p>", true)]
    [InlineData("  ", "<p>only html</p>", true)]
    public void The_text_is_shown_when_the_html_is_simple(string? text, string? html, bool frame) => Assert.Equal(frame, MailShape.NeedsFrame(text, html));

    [Fact]
    public void A_conversation_reads_each_mail_once_and_leaves_drafts_and_trash_out()
    {
        var day = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        MailCopy Copy(string id, string role, int hour) => new(role, 1, id, "t", day.AddHours(hour), role, role);
        var copies = new[] { Copy("a", "label", 1), Copy("a", "inbox", 1), Copy("b", "sent", 2), Copy("c", "drafts", 3), Copy("d", "trash", 4) };

        var picked = Picked.From(copies, "a", all: false);
        Assert.Equal(["b", "a"], picked.Refs.Select(r => r.GmailId));
        Assert.Equal("inbox", picked.Refs[1].FolderId);
        Assert.Equal(0, picked.Older);
        Assert.Equal(["d", "b", "a"], Picked.From(copies, "d", all: false).Refs.Select(r => r.GmailId));

        var many = Enumerable.Range(1, 15).Select(i => Copy("m" + i.ToString("00"), "inbox", i)).ToList();
        var newest = Picked.From(many, "m02", all: false);
        Assert.Equal(11, newest.Refs.Count);          // the ten newest and the one opened
        Assert.Equal("m02", newest.Refs[^1].GmailId);
        Assert.Equal(4, newest.Older);
        Assert.Equal(15, Picked.From(many, "m02", all: true).Refs.Count);
    }

    [Fact]
    public void The_store_forgets_after_five_minutes_and_holds_each_persons_mail_apart()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        using var store = new HtmlStore(clock);
        Guid anna = Guid.NewGuid(), bert = Guid.NewGuid(), account = Guid.NewGuid();
        store.Put(anna, account, "g1", "<p>one</p>");
        Assert.Equal("<p>one</p>", store.Get(anna, account, "g1"));
        Assert.Null(store.Get(bert, account, "g1"));
        Assert.Null(store.Get(anna, Guid.NewGuid(), "g1"));
        clock.Now = clock.Now.AddMinutes(4);
        Assert.NotNull(store.Get(anna, account, "g1"));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Null(store.Get(anna, account, "g1"));
    }

    [Fact]
    public void The_store_has_a_limit_per_person_and_in_all()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        using var store = new HtmlStore(clock, personLimit: 100, totalLimit: 160);          // bytes: two per character
        Guid anna = Guid.NewGuid(), bert = Guid.NewGuid(), account = Guid.NewGuid();
        var thirty = new string('x', 30);                                                   // 60 bytes
        store.Put(anna, account, "1", thirty);
        store.Put(anna, account, "2", thirty);                                              // 120 bytes of one person: the oldest goes
        Assert.Null(store.Get(anna, account, "1"));
        store.Put(bert, account, "3", thirty);
        store.Put(bert, account, "4", new string('x', 20));                                 // 160 bytes in all: fits
        Assert.Equal(3, store.Count);
        store.Put(Guid.NewGuid(), account, "5", thirty);                                    // over the total: the oldest of all goes
        Assert.Null(store.Get(anna, account, "2"));
        store.Put(anna, account, "6", new string('x', 51));                                 // larger than a person may hold: not kept
        Assert.Null(store.Get(anna, account, "6"));
        store.Forget(bert, account);
        Assert.Null(store.Get(bert, account, "3"));
        Assert.Equal(1, store.Count);
    }
}
