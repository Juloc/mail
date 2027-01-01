using System.Diagnostics;
using System.Net;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;
using Base.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>A pressed mail shows at once (DECISIONS 70): nobody waits for the mailbox before something is shown. The stand-in mailbox here answers after 3 s.</summary>
public sealed class OpenAtOnceTests
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(3), AtOnce = TimeSpan.FromSeconds(1.5);
    private const string Ben = "Ben Muster <ben@example.com>";

    private static string Part(Reader a, string id, string half = "conversation.top") => $"/mail/conversation?account={a.Account:D}&id={id}&half={half}";

    // the address the page's live region asks
    private static string RegionOf(string page, string half = "conversation.top") =>
        System.Text.RegularExpressions.Regex.Match(page, $"data-region=\"{half}\" data-src=\"([^\"]+)\"").Groups[1].Value;

    private static bool SaysSlow(string page) => page.Contains("Das Postfach braucht gerade lange") || page.Contains("The mailbox is slow right now");

    // the texts are in memory, as after an opening or the warm-up; which mails the conversation has is not
    private static async Task RememberAsync(ReadingKit kit, Reader a, params MailHeader[] mails)
    {
        var memory = kit.Kit.App.Services.GetRequiredService<MailMemory>();
        foreach (var mail in await a.Server.ReadThreadAsync([.. mails.Select(m => new ThreadRef(m.FolderId, m.Uid, m.GmailId))], default)) memory.Put(a.Id, a.Account, mail);
    }

    private static async Task<(string Page, TimeSpan Took)> TimedAsync(ReadingKit kit, Reader a, string url)
    {
        var watch = Stopwatch.StartNew();
        var page = await kit.PageAsync(a, url);
        return (page, watch.Elapsed);
    }

    [Fact]
    public async Task With_the_texts_in_memory_the_page_does_not_wait_and_the_archived_mail_comes_by_the_part()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Kept");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Kept", "the text in memory");
        await kit.SyncAsync(a);
        a.Server.InThread("th", "[Gmail]/All Mail", Ben, "Kept", "only in all mail", date: new DateTimeOffset(2000, 1, 1, 12, 0, 0, TimeSpan.Zero));
        await RememberAsync(kit, a, mail);
        a.Server.Delay = Slow;

        var (page, took) = await TimedAsync(kit, a, ReadingKit.Address(a, mail.GmailId));
        a.Server.Delay = TimeSpan.Zero;          // the question on its way still takes its 3 s
        var whole = await kit.PageAsync(a, Part(a, mail.GmailId, "conversation.rest"));

        Assert.True(took < AtOnce, $"the page took {took.TotalSeconds:0.00} s");
        Assert.Contains("the text in memory", page);
        Assert.Contains("data-region=\"conversation.rest\"", page);
        Assert.DoesNotContain("only in all mail", page);
        Assert.Contains("only in all mail", whole);
        // now everything is known: the next opening is plain
        var again = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("only in all mail", again);
        Assert.DoesNotContain("data-region=\"conversation", again);
    }

    [Fact]
    public async Task A_text_that_is_not_here_yet_leaves_head_and_first_words_and_comes_by_the_part()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Coming");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Coming", "the first words " + new string('x', 250) + " the end of the text");
        await kit.SyncAsync(a);
        a.Server.Delay = Slow;

        var watch = Stopwatch.StartNew();
        var both = await Task.WhenAll(kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)), kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));          // two presses in a row
        Assert.True(watch.Elapsed < AtOnce, $"the pages took {watch.Elapsed.TotalSeconds:0.00} s");
        foreach (var page in both)
        {
            Assert.Contains("the first words", page);
            Assert.DoesNotContain("the end of the text", page);
            Assert.False(page.Contains("Das Postfach braucht gerade lange") || page.Contains("The mailbox is slow right now"));
            Assert.Contains("http-equiv=\"refresh\"", page);          // without script the page asks again
        }
        Assert.False((await kit.CacheAsync(a)).Single().Seen);          // not shown, not read
        a.Server.Delay = TimeSpan.Zero;

        var part = await kit.PageAsync(a, RegionOf(both[0]));

        Assert.Contains("the end of the text", part);
        Assert.True((await kit.CacheAsync(a)).Single().Seen);
        Assert.Single(a.Server.Read);          // both presses and the part asked once
        var again = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("the end of the text", again);
        Assert.DoesNotContain("http-equiv=\"refresh\"", again);
    }

    [Fact]
    public async Task A_mail_marked_unread_meanwhile_stays_unread_when_the_part_is_asked_again()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Again");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Again", "some words");
        await kit.SyncAsync(a);
        a.Server.Delay = TimeSpan.FromMilliseconds(500);
        var region = RegionOf(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        a.Server.Delay = TimeSpan.Zero;
        await kit.PageAsync(a, region);
        Assert.True((await kit.CacheAsync(a)).Single().Seen);

        // on another device: the next sync brings it into Mail's copy
        await kit.Kit.App.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().ExecAsync("update mail_header set seen = false where owner_id = $1", default, a.Id);
        kit.Kit.App.Services.GetRequiredService<MailMemory>().MarkSeen(a.Id, a.Account, [mail.GmailId], false);
        await kit.PageAsync(a, region);          // a reconnect of the stream asks the same address again

        Assert.False((await kit.CacheAsync(a)).Single().Seen);
    }

    [Fact]
    public async Task A_mailbox_that_does_not_answer_says_so_only_after_the_wait()
    {
        await using var kit = await ReadingKit.StartAsync(new ReadLimits(TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(600)));
        var a = await kit.PersonAsync("Anna Silent");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Silent", "some words");
        await kit.SyncAsync(a);
        a.Server.Hang = true;

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        var part = await kit.PageAsync(a, RegionOf(page));

        Assert.False(SaysSlow(page));
        Assert.True(SaysSlow(part));
        Assert.Contains("some words", part);
        Assert.DoesNotContain("btn-quiet", part[..part.IndexOf("some words", StringComparison.Ordinal)]);          // still being read: nothing to press
        Assert.False((await kit.CacheAsync(a)).Single().Seen);
    }

    [Fact]
    public async Task A_text_that_comes_after_the_wait_takes_the_place_of_the_sentence()
    {
        await using var kit = await ReadingKit.StartAsync(new ReadLimits(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500)));
        var a = await kit.PersonAsync("Anna Late");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Late", "the first words " + new string('x', 250) + " the end of the text");
        await kit.SyncAsync(a);
        a.Server.Delay = TimeSpan.FromSeconds(1);

        var region = RegionOf(await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        var slow = await kit.PageAsync(a, region);
        Assert.True(SaysSlow(slow));
        a.Server.Delay = TimeSpan.Zero;
        await Task.Delay(1500);
        var late = await kit.PageAsync(a, region);          // what the region asks when it is told

        Assert.False(SaysSlow(late));
        Assert.Contains("the end of the text", late);
        Assert.Single(a.Server.Read);
    }

    [Fact]
    public async Task A_mailbox_that_fails_in_the_middle_leaves_the_texts_memory_holds()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Middle");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Middle", "the text in memory");
        await kit.SyncAsync(a);
        await RememberAsync(kit, a, mail);
        a.Server.Away = true;

        Assert.Contains("the text in memory", await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        var part = await kit.PageAsync(a, Part(a, mail.GmailId));
        Assert.Contains("the text in memory", part);
        Assert.False(part.Contains("Das Postfach braucht gerade lange") || part.Contains("The mailbox is slow right now"));
    }

    [Fact]
    public async Task Another_persons_conversation_is_not_there_for_the_part_either()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Owner");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Private", "only for Anna");
        await kit.SyncAsync(a);
        await RememberAsync(kit, a, mail);
        var other = await kit.PersonAsync("Olga Other", address: "olga@example.com");

        var page = await kit.GetAsync(other, ReadingKit.Address(a, mail.GmailId));
        var part = await kit.GetAsync(other, Part(a, mail.GmailId));

        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, part.StatusCode);
        Assert.DoesNotContain("only for Anna", await part.Content.ReadAsStringAsync());
    }
}
