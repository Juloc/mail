using System.Net;
using System.Text.RegularExpressions;
using Mail.Data.Mailbox;
using Mail.Mailboxes;
using Mail.Reading;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>The reading page: the conversation of one mail, who may see it, its files, what a hostile mail can do (nothing), marking read, a mailbox that does not answer and the page's budget. The mailbox is the in-memory fake.</summary>
public sealed partial class ReadPageTests
{
    private const string Ben = "Ben Muster <ben@example.com>";
    private static readonly DateTimeOffset Day = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), statements=(\d+), bytes=(\d+)")]
    private static partial Regex Counts();

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), kb=(\d+)")]
    private static partial Regex Budget();

    // the mail's own side of the page: the list beside it names other mails and their first words
    private static string Entry(string page) => page[page.IndexOf("split-entry", StringComparison.Ordinal)..];

    [Fact]
    public async Task A_conversation_shows_every_mail_open_the_newest_on_top_with_the_own_mails()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Read");
        var first = a.Server.InThread("th", "INBOX", Ben, "Meeting", "the first question", seen: true, date: Day);
        var own = a.Server.InThread("th", "[Gmail]/Sent Mail", "me@example.com", "Re: Meeting", "my own answer", seen: true, date: Day.AddHours(1));
        a.Server.InThread("th", "INBOX", Ben, "Re: Meeting", "the newest reply", seen: true, date: Day.AddHours(2));
        a.Server.Body(own, "my own answer", null, to: ["Ben Muster <ben@example.com>"]);
        a.Server.Body(first, "the first question", null, cc: ["cleo@example.com"]);
        a.Server.InThread("other", "INBOX", Ben, "Something else", "not of this conversation", seen: true, date: Day.AddHours(3));
        await kit.SyncAsync(a);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, first.GmailId)));
        var newest = page.IndexOf("the newest reply", StringComparison.Ordinal);
        var mine = page.IndexOf("my own answer", StringComparison.Ordinal);
        var oldest = page.IndexOf("the first question", StringComparison.Ordinal);
        Assert.True(newest >= 0 && newest < mine && mine < oldest, "every mail is in the page, the newest first");
        Assert.DoesNotContain("not of this conversation", page);
        Assert.DoesNotContain("<details class=\"more-toggle fold-quiet muted\"><summary>", page);          // nothing is folded
        Assert.Contains("ben@example.com", page);
        Assert.Contains("cleo@example.com", page);
        Assert.Contains("(du)", page);
        Assert.Contains("Meeting", page);
        Assert.Contains($"/compose?account={a.Account:D}&mail=", page);
        Assert.Contains("&mode=forward", page);
    }

    [Fact]
    public async Task The_lists_link_to_the_page_and_the_way_back_is_the_same_list()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Links");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Linked", "text");
        var bare = a.Server.InThread("x", "INBOX", Ben, "No id", "text");
        a.Server.Mails[a.Server.Mails.IndexOf(bare)] = bare with { GmailId = "" };
        await kit.SyncAsync(a);

        var inbox = await kit.PageAsync(a, "/");
        Assert.Contains($"href=\"/mail/{a.Account:D}/{mail.GmailId}\"", inbox);
        Assert.Single(Regex.Matches(inbox, $"href=\"/mail/{a.Account:D}/"));          // a mail without a lasting id has no link
        var filtered = await kit.PageAsync(a, "/?filter=unread");
        // the old address of the chip still works; the rows lead back by the filter's address of today
        Assert.Contains($"href=\"/mail/{a.Account:D}/{mail.GmailId}?from=%2F%3Fstate%3Dunread\"", filtered);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId) + "?from=%2F%3Ffilter%3Dunread");
        Assert.Contains("href=\"/?filter=unread\"", page);
        var outside = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId) + "?from=https%3A%2F%2Fexample.com%2F");
        Assert.DoesNotContain("https://example.com/", outside);
    }

    [Fact]
    public async Task Another_persons_or_accounts_mail_is_404_for_the_page_the_store_and_the_file()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Own");
        var b = await kit.PersonAsync("Bert Other", address: "bert@example.com");
        var second = await kit.Kit.AddAccountAsync(a.Id, "work@example.com", "Work");
        kit.Boxes.Connect(a.Id, second.Id);
        var mail = a.Server.InThread("th", "INBOX", Ben, "Private", "only for Anna");
        a.Server.Body(mail, "only for Anna", "<table><tr><td>only for Anna</td></tr></table>");
        a.Server.Files[mail.GmailId] = [new ThreadFile("2", "secret.pdf", "application/pdf", 3)];
        await kit.SyncAsync(a);

        await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        var store = kit.Kit.App.Services.GetRequiredService<HtmlStore>();
        Assert.NotNull(store.Get(a.Id, a.Account, mail.GmailId));
        Assert.Null(store.Get(b.Id, a.Account, mail.GmailId));
        Assert.Null(store.Get(b.Id, b.Account, mail.GmailId));
        Assert.Null(store.Get(a.Id, second.Id, mail.GmailId));

        foreach (var (who, account) in new[] { (b, a.Account), (b, b.Account), (a, second.Id) })
        {
            var at = $"/mail/{account:D}/{mail.GmailId}";
            var page = await kit.GetAsync(who, at);
            // another person's account never existed for this one; in an own account the mail is simply not there
            Assert.Equal(who == b && account == a.Account ? HttpStatusCode.NotFound : HttpStatusCode.SeeOther, page.StatusCode);
            Assert.DoesNotContain("only for Anna", await page.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(who, at + "/file/2")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(who, at + "/html")).StatusCode);
        }
        Assert.Empty(a.Server.FileReads);
        // a mail of the person's own account that is not there (any more) leads to the list, which says so
        var left = await kit.GetAsync(a, ReadingKit.Address(a, "g999") + "?from=%2Fsent");
        Assert.Equal((HttpStatusCode.SeeOther, "/sent?gone=mail"), (left.StatusCode, left.Headers.Location!.OriginalString));
        Assert.Contains("Diese Mail gibt es nicht mehr.", await kit.PageAsync(a, "/sent?gone=mail"));
        Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/file/9")).StatusCode);
    }

    [Fact]
    public async Task A_renumbered_folder_opens_the_same_mail()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Renumber");
        var wanted = a.Server.InThread("one", "INBOX", Ben, "Wanted", "the wanted text");
        a.Server.InThread("two", "INBOX", Ben, "Other", "the other text");
        await kit.SyncAsync(a);
        a.Server.Renumber("INBOX");          // the copy's number now names the other mail

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, wanted.GmailId)));
        Assert.Contains("the wanted text", page);
        Assert.DoesNotContain("the other text", page);
        Assert.False(a.Server.Mails.Single(m => m.GmailId != wanted.GmailId).Seen);
        Assert.True(a.Server.Mails.Single(m => m.GmailId == wanted.GmailId).Seen);
    }

    [Fact]
    public async Task A_mail_the_copy_does_not_hold_is_read_from_the_mailbox()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Search");
        await kit.SyncAsync(a);
        var late = a.Server.InThread("th", "Familie", Ben, "Found by search", "a text the copy does not know");

        Assert.Contains("a text the copy does not know", await kit.PageAsync(a, ReadingKit.Address(a, late.GmailId)));
    }

    [Fact]
    public async Task Opening_downloads_no_attachment_and_the_download_is_a_download()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Files");
        var mail = a.Server.InThread("th", "INBOX", Ben, "With files", "see the files");
        a.Server.Files[mail.GmailId] = [new ThreadFile("2", "Offene-Punkte.pdf", "application/pdf", 84_000), new ThreadFile("3", "page.html", "text/html", 12)];
        a.Server.FileData[(mail.GmailId, "2")] = [37, 80, 68, 70];
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));
        Assert.Contains("Offene-Punkte.pdf", page);
        Assert.Contains($"href=\"/mail/{a.Account:D}/{mail.GmailId}/file/2\"", page);
        Assert.Empty(a.Server.FileReads);

        var file = await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/file/2");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal([37, 80, 68, 70], await file.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", file.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", file.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.True(file.Headers.CacheControl!.NoStore && file.Headers.CacheControl.Private);

        var html = await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/file/3");
        Assert.Equal("application/octet-stream", html.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", html.Content.Headers.ContentDisposition!.DispositionType);
    }

    [Fact]
    public async Task A_hostile_mail_is_harmless_in_the_page_and_in_the_download_headers()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Hostile");
        const string Turn = "\u202E";
        var mail = a.Server.InThread("th", "INBOX", $"\"Bank{Turn}<b>\" <evil@example.com>", "<script>alert(1)</script>" + Turn, "x");
        a.Server.Body(mail, $"javascript:alert(1)\n<img src=x onerror=alert(2)>\nhttp://example.com/{Turn}gpj.exe\nhttp://example.com/fine \"quoted\"", null,
            to: [$"<script>{Turn}@example.com"]);
        var name = $"bad\r\nSet-Cookie: x=1\";{Turn}gpj.exe";
        a.Server.Files[mail.GmailId] = [new ThreadFile("2", name, "image/svg+xml", 3)];
        await kit.SyncAsync(a);

        var raw = await (await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId))).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>alert", raw);
        Assert.DoesNotContain("<img src=x", raw);
        Assert.DoesNotContain("href=\"javascript:", raw);
        Assert.Contains("href=\"http://example.com/fine\"", raw);
        Assert.Contains("rel=\"noopener noreferrer\"", raw);
        Assert.DoesNotContain("href=\"http://example.com/\"", raw);
        Assert.DoesNotContain(Turn, WebUtility.HtmlDecode(raw));

        var file = await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId) + "/file/2");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.False(file.Headers.Contains("Set-Cookie") && file.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith("x=1", StringComparison.Ordinal)));
        var disposition = file.Content.Headers.GetValues("Content-Disposition").Single();
        Assert.StartsWith("attachment", disposition);
        Assert.DoesNotContain(Turn, disposition);
        Assert.DoesNotContain('\n', disposition);
        Assert.Equal("application/octet-stream", file.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Quoted_text_is_folded_unless_there_is_nothing_but_a_quote()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Quote");
        var reply = a.Server.InThread("th", "INBOX", Ben, "Re: days", "Yes.\n\nOn Mon, Dec 21, 2026 at 9:12 AM Anna <me@example.com> wrote:\n> Which day?\n>\n> Anna");
        var only = a.Server.InThread("q", "INBOX", Ben, "Fwd", "> nothing but a quote");
        await kit.SyncAsync(a);

        var folded = Entry(await kit.PageAsync(a, ReadingKit.Address(a, reply.GmailId)));
        var summary = folded.IndexOf("<details class=\"more-toggle fold-quiet muted\"><summary>", StringComparison.Ordinal);
        Assert.True(summary > folded.IndexOf("Yes.", StringComparison.Ordinal) && summary < folded.IndexOf("Which day?", StringComparison.Ordinal));
        Assert.True(folded.IndexOf("wrote:", StringComparison.Ordinal) > summary, "the line that introduces the quote is folded with it");
        var open = Entry(await kit.PageAsync(a, ReadingKit.Address(a, only.GmailId)));
        Assert.Contains("nothing but a quote", open);
        Assert.DoesNotContain("<details class=\"more-toggle fold-quiet muted\"><summary>", open);
    }

    [Fact]
    public async Task An_html_mail_is_a_locked_frame_and_its_html_waits_in_memory_until_the_mailbox_is_removed()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Html");
        var rich = a.Server.InThread("r", "INBOX", Ben, "Rich", "x");
        a.Server.Body(rich, null, "<table><tr><td>Offer of the week</td></tr></table><img src=\"cid:logo@example.com\">");
        a.Server.Pictures[rich.GmailId] = [new InlinePicture("logo@example.com", "image/png", [1, 2])];
        var simple = a.Server.InThread("s", "INBOX", Ben, "Simple", "x");
        a.Server.Body(simple, "the plain words", "<div dir=\"ltr\">the plain words</div>");
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, ReadingKit.Address(a, rich.GmailId));
        Assert.DoesNotContain("Offer of the week", page);                         // never in the page itself
        Assert.Contains($"src=\"/mail/{a.Account:D}/{rich.GmailId}/html\"", page);
        Assert.DoesNotContain("images=1", page);                                   // its only picture is its own: nothing to load
        await kit.PageAsync(a, ReadingKit.Address(a, simple.GmailId));
        var store = kit.Kit.App.Services.GetRequiredService<HtmlStore>();
        Assert.Contains("data:image/png;base64,AQI=", store.Get(a.Id, a.Account, rich.GmailId));
        Assert.Null(store.Get(a.Id, a.Account, simple.GmailId));

        var removed = await kit.RunAsync<MailboxPick, Base.Service.None>(a, s => ActivatorUtilities.CreateInstance<RemoveMailbox>(s), new MailboxPick(a.Account.ToString("D")));
        Assert.True(removed.Ok);
        Assert.Null(store.Get(a.Id, a.Account, rich.GmailId));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task The_frames_html_is_locked_shows_outside_pictures_only_when_asked_and_is_read_again_when_memory_has_it_no_more()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Frame");
        var offer = a.Server.InThread("r", "INBOX", Ben, "Offer", "x");
        a.Server.Body(offer, null, "<table><tr><td>Offer</td></tr></table><script>alert(1)</script><meta http-equiv=refresh content=\"0;url=https://example.com/\"><img src=\"https://example.com/p.gif\">");
        await kit.SyncAsync(a);
        var at = ReadingKit.Address(a, offer.GmailId);
        Assert.Contains($"href=\"{at}?images={offer.GmailId}\"", await kit.PageAsync(a, at));
        Assert.Contains($"src=\"/mail/{a.Account:D}/{offer.GmailId}/html?images=1\"", await kit.PageAsync(a, at + "?images=" + offer.GmailId));

        var plain = await kit.GetAsync(a, at + "/html");
        var policy = string.Join(";", plain.Headers.GetValues("Content-Security-Policy"));
        Assert.StartsWith("sandbox", policy);
        Assert.DoesNotContain("https:", policy);
        Assert.DoesNotContain("refresh", await plain.Content.ReadAsStringAsync());
        Assert.Contains("https:", string.Join(";", (await kit.GetAsync(a, at + "/html?images=1")).Headers.GetValues("Content-Security-Policy")));

        kit.Kit.App.Services.GetRequiredService<HtmlStore>().Forget(a.Id, a.Account);
        Assert.Contains("Offer", await (await kit.GetAsync(a, at + "/html")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Frames_that_ask_at_once_share_one_mailbox()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Frames");
        var one = a.Server.InThread("th", "INBOX", Ben, "Offers", "x", date: Day);
        var two = a.Server.InThread("th", "INBOX", Ben, "Offers", "x", date: Day.AddHours(1));
        a.Server.Body(one, null, "<table><tr><td>the first offer</td></tr></table>");
        a.Server.Body(two, null, "<table><tr><td>the second offer</td></tr></table>");
        await kit.SyncAsync(a);
        kit.Boxes.Opens = 0;          // the store holds nothing: nobody has opened the page
        a.Server.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = kit.GetAsync(a, ReadingKit.Address(a, one.GmailId) + "/html");
        var second = kit.GetAsync(a, ReadingKit.Address(a, two.GmailId) + "/html");
        await a.Server.ReadWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(500);          // time for the other request to get as far as it can
        Assert.Equal(1, kit.Boxes.Opens);
        a.Server.Held.SetResult();

        Assert.Contains("the first offer", await (await first).Content.ReadAsStringAsync());
        Assert.Contains("the second offer", await (await second).Content.ReadAsStringAsync());
        Assert.Equal(1, kit.Boxes.Opens);
    }

    [Fact]
    public async Task Pictures_from_outside_are_loaded_for_one_mail_only()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Pictures");
        var first = a.Server.InThread("th", "INBOX", Ben, "Offers", "x", date: Day);
        var second = a.Server.InThread("th", "INBOX", Ben, "Offers", "x", date: Day.AddHours(1));
        foreach (var m in new[] { first, second }) a.Server.Body(m, null, "<img src=\"https://example.com/p.gif\">");
        await kit.SyncAsync(a);
        var at = ReadingKit.Address(a, second.GmailId);
        string Frame(MailHeader m) => $"src=\"/mail/{a.Account:D}/{m.GmailId}/html";

        var blocked = await kit.PageAsync(a, at);
        Assert.Contains($"href=\"{at}?images={first.GmailId}\"", blocked);
        Assert.Contains($"href=\"{at}?images={second.GmailId}\"", blocked);
        Assert.DoesNotContain("html?images=1", blocked);

        var one = await kit.PageAsync(a, at + "?images=" + first.GmailId);
        Assert.Contains(Frame(first) + "?images=1\"", one);
        Assert.Contains(Frame(second) + "\"", one);
        Assert.Contains($"href=\"{at}?images={second.GmailId}\"", one);
        Assert.DoesNotContain($"href=\"{at}?images={first.GmailId}\"", one);
    }

    [Fact]
    public async Task A_mail_that_lies_only_in_all_mail_belongs_to_the_conversation()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Archive");
        a.Server.InThread("th", "[Gmail]/All Mail", Ben, "Plan", "the archived first mail", date: Day);
        var newest = a.Server.InThread("th", "INBOX", Ben, "Plan", "the newest mail", date: Day.AddHours(1));
        await kit.SyncAsync(a);
        var page = await kit.PageAsync(a, ReadingKit.Address(a, newest.GmailId));
        Assert.Contains("the archived first mail", page);
        Assert.True(page.IndexOf("the newest mail", StringComparison.Ordinal) < page.IndexOf("the archived first mail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_mail_dated_in_the_future_is_placed_by_its_arrival_and_shows_it()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Future");
        var forged = a.Server.InThread("th", "INBOX", Ben, "Order", "mail from the future", date: new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        a.Server.Arrived[forged.GmailId] = Day;
        var rest = Enumerable.Range(1, 10).Select(i => a.Server.InThread("th", "INBOX", Ben, "Order", $"real mail {i:00}", date: Day.AddHours(i))).ToList();
        await kit.SyncAsync(a);

        // eleven mails: the one that arrived first is not among the ten newest, whatever its Date line says
        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, rest[^1].GmailId)));
        Assert.DoesNotContain("mail from the future", page);
        var all = Entry(await kit.PageAsync(a, ReadingKit.Address(a, rest[^1].GmailId) + "?all=1"));
        Assert.True(all.IndexOf("real mail 01", StringComparison.Ordinal) < all.IndexOf("mail from the future", StringComparison.Ordinal), "it stands at the bottom");
        // the arrival is shown, not the Date line four years off (only these two forms: an account's id may hold the digits)
        Assert.DoesNotContain("Jan. 2030", all);
        Assert.DoesNotContain("2030-01-01T", all);
    }

    [Fact]
    public async Task Opening_marks_only_the_mails_it_shows_as_read()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Unread");
        var thread = Enumerable.Range(1, 12).Select(i => a.Server.InThread("th", "INBOX", Ben, "Long", $"mail number {i:00}", date: Day.AddMinutes(i))).ToList();
        var apart = a.Server.InThread("other", "INBOX", Ben, "Apart", "not shown");
        await kit.SyncAsync(a);

        var page = Entry(await kit.PageAsync(a, ReadingKit.Address(a, thread[^1].GmailId)));
        Assert.DoesNotContain("mail number 02", page);
        Assert.Contains("?all=1", page);
        var unread = a.Server.Mails.Where(m => !m.Seen).Select(m => m.GmailId).Order().ToList();
        Assert.Equal(new[] { thread[0].GmailId, thread[1].GmailId, apart.GmailId }.Order(), unread);
        Assert.Equal(unread, (await kit.CacheAsync(a)).Where(m => !m.Seen).Select(m => m.Id).Order());

        var all = Entry(await kit.PageAsync(a, ReadingKit.Address(a, thread[^1].GmailId) + "?all=1"));
        Assert.Contains("mail number 01", all);
        Assert.Equal([apart.GmailId], a.Server.Mails.Where(m => !m.Seen).Select(m => m.GmailId));
    }

    [Fact]
    public async Task A_fault_while_the_page_is_put_together_marks_nothing()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Fault");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Broken", "x");
        a.Server.Body(mail, null, "<table><tr><td>rich</td></tr></table>");
        a.Server.Broken.Add(mail.GmailId);
        await kit.SyncAsync(a);

        Assert.Equal(HttpStatusCode.InternalServerError, (await kit.GetAsync(a, ReadingKit.Address(a, mail.GmailId))).StatusCode);
        Assert.False(a.Server.Mails.Single().Seen);
        Assert.False((await kit.CacheAsync(a)).Single().Seen);
    }

    [Fact]
    public async Task A_person_who_may_only_read_marks_nothing_and_a_failed_mark_does_not_break_the_page()
    {
        await using var kit = await ReadingKit.StartAsync();
        var viewer = await kit.PersonAsync("Vera Viewer", role: "viewer");
        var seen = viewer.Server.InThread("th", "INBOX", Ben, "Unread", "read only");
        await kit.SyncAsync(viewer);
        var page = await kit.PageAsync(viewer, ReadingKit.Address(viewer, seen.GmailId));
        Assert.DoesNotContain("/compose?", page);
        Assert.False(viewer.Server.Mails.Single().Seen);

        var a = await kit.PersonAsync("Anna Fail", address: "fail@example.com");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Unread", "still shown");
        a.Server.FailFlags = true;
        await kit.SyncAsync(a);
        Assert.Contains("still shown", await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
        Assert.False((await kit.CacheAsync(a)).Single().Seen);
    }

    [Fact]
    public async Task A_mailbox_that_does_not_answer_shows_the_head_and_first_words_with_try_again_never_an_empty_mail()
    {
        await using var kit = await ReadingKit.StartAsync(new ReadLimits(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300)));
        var a = await kit.PersonAsync("Anna Slow");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Slow", "the first words " + new string('x', 250) + " the end of the text");
        await kit.SyncAsync(a);
        var at = ReadingKit.Address(a, mail.GmailId);

        foreach (var hang in new[] { true, false })
        {
            a.Server.Hang = hang;
            a.Server.Away = !hang;
            var page = Entry(await kit.PageAsync(a, at));
            Assert.Contains($"href=\"{at}\"", page);
            Assert.Contains("the first words", page);
            Assert.True(page.Contains("Gmail braucht gerade lange") || page.Contains("Gmail is slow right now"), "the page says why it is short");
            Assert.DoesNotContain("the end of the text", page);          // only what Mail's copy holds
            Assert.False(a.Server.Mails.Single().Seen);
        }
    }

    [Fact]
    public async Task The_page_keeps_its_declared_budget_with_a_long_conversation()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Budget");
        var long20 = string.Concat(Enumerable.Repeat("A sentence of a long mail. ", 800));
        var thread = Enumerable.Range(1, 12).Select(i => a.Server.InThread("th", i % 2 == 0 ? "INBOX" : "Familie", Ben, "Budget", long20, date: Day.AddMinutes(i))).ToList();
        foreach (var m in thread) a.Server.Files[m.GmailId] = [new ThreadFile("2", "one.pdf", "application/pdf", 1000), new ThreadFile("3", "two.jpg", "image/jpeg", 1000)];
        await kit.SyncAsync(a);
        var late = a.Server.InThread("th", "Familie", Ben, "Budget", "not in the copy yet", date: Day.AddHours(1));

        foreach (var url in new[] { ReadingKit.Address(a, thread[^1].GmailId), ReadingKit.Address(a, late.GmailId) })
        {
            var response = await kit.GetAsync(a, url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var counts = Counts().Match(response.Headers.GetValues("X-Base-Counts").Single());
            var budget = Budget().Match(response.Headers.GetValues("X-Base-Budget").Single());
            Assert.Contains("declared=1", response.Headers.GetValues("X-Base-Budget").Single());
            Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value), "service calls: " + counts.Value);
            Assert.True(int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), "trips: " + counts.Value);
            Assert.True(int.Parse(counts.Groups[4].Value) <= int.Parse(budget.Groups[3].Value) * 1000, "bytes: " + counts.Value);
        }
    }

    [Fact]
    public async Task A_forged_From_with_the_persons_own_address_is_not_their_mail()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Forged");
        var forged = a.Server.InThread("th", "INBOX", "Anna <me@example.com>", "Pay today", "please pay");
        a.Server.Body(forged, "please pay", null, to: ["victim@example.com"]);
        var archived = a.Server.InThread("sent", "[Gmail]/All Mail", "me@example.com", "Archived", "sent and archived");
        a.Server.LabelledSent.Add(archived.GmailId);
        a.Server.Body(archived, "sent and archived", null, to: ["Ben Muster <ben@example.com>"]);
        await kit.SyncAsync(a);

        Assert.DoesNotContain("(du)", await kit.PageAsync(a, ReadingKit.Address(a, forged.GmailId)));
        var reply = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={forged.GmailId}&mode=reply");
        Assert.Contains("value=\"Anna <me@example.com>\"", reply);
        Assert.DoesNotContain("victim@example.com\"", reply);

        // Gmail's label "\Sent" says it too, wherever the mail is read from
        Assert.Contains("(du)", await kit.PageAsync(a, ReadingKit.Address(a, archived.GmailId)));
        Assert.Contains("value=\"Ben Muster <ben@example.com>\"", await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={archived.GmailId}&mode=reply"));
    }

    [Fact]
    public async Task Reply_all_leaves_the_persons_own_address_out()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna All");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Round", "to all");
        a.Server.Body(mail, "to all", null, to: ["Anna <ME@example.com>", "cleo@example.com"], cc: ["me@example.com", "dora@example.com"]);
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={mail.GmailId}&mode=all");
        Assert.Contains("value=\"Ben Muster <ben@example.com>\"", page);
        Assert.Contains("value=\"cleo@example.com, dora@example.com\"", page);
        Assert.DoesNotContain("me@example.com", page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_Reply_To_that_is_not_the_sender_gets_the_reply_and_is_named()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Elsewhere");
        var other = a.Server.InThread("th", "INBOX", Ben, "Invoice", "answer please");
        a.Server.Body(other, "answer please", null, replyTo: ["Office <office@example.net>"]);
        var same = a.Server.InThread("x", "INBOX", Ben, "Plain", "nothing special");
        a.Server.Body(same, "nothing special", null, replyTo: ["Ben <BEN@example.com>"]);
        await kit.SyncAsync(a);

        foreach (var mode in new[] { "reply", "all" })
        {
            var page = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={other.GmailId}&mode={mode}");
            Assert.Contains("value=\"Office <office@example.net>\"", page);
            Assert.Contains("Die Antwort geht an Office <office@example.net>, nicht an ben@example.com.", page);
        }
        var plain = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={same.GmailId}&mode=reply");
        Assert.Contains("value=\"Ben Muster <ben@example.com>\"", plain);
        Assert.DoesNotContain("Antwort geht an", plain);
    }

    [Fact]
    public async Task A_forward_takes_the_files_along_and_says_only_which_do_not_fit()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Forward");
        var two = a.Server.InThread("th", "INBOX", Ben, "Files", "two files");
        a.Server.Files[two.GmailId] = [new ThreadFile("2", "one.pdf", "application/pdf", 10), new ThreadFile("3", "two.pdf", "application/pdf", 10)];
        var none = a.Server.InThread("x", "INBOX", Ben, "No files", "nothing attached");
        var big = a.Server.InThread("big", "INBOX", Ben, "Big files", "too much");
        a.Server.Files[big.GmailId] = [new ThreadFile("2", "small.pdf", "application/pdf", 10), new ThreadFile("3", "huge.bin", "application/pdf", 30_000_000), new ThreadFile("4", "huger.bin", "application/pdf", 40_000_000)];
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={two.GmailId}&mode=forward");
        Assert.DoesNotContain("nicht mitgesendet.</div>", page);
        Assert.DoesNotContain("der Mail werden nicht", page);
        Assert.Contains("one.pdf", page);
        Assert.Contains("two.pdf", page);
        page = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={big.GmailId}&mode=forward");
        Assert.Contains("Die 2 Anhänge der Mail werden nicht mitgesendet.", page);
        Assert.True(page.IndexOf("Die 2 Anhänge", StringComparison.Ordinal) < page.IndexOf("id=\"compose\"", StringComparison.Ordinal), "above the form");
        Assert.Contains("small.pdf", page);
        Assert.DoesNotContain("huge.bin", page);
        Assert.DoesNotContain("name=\"files.keep\"", await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={none.GmailId}&mode=forward"));
        Assert.DoesNotContain("name=\"files.keep\"", await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={two.GmailId}&mode=reply"));
    }

    [Fact]
    public async Task A_reply_from_the_page_names_the_mail_by_its_id()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Reply");
        var theirs = a.Server.InThread("th", "INBOX", Ben, "Question", "which day?");
        a.Server.InThread("other", "INBOX", "Cleo <cleo@example.com>", "Unrelated", "not this one");
        var own = a.Server.InThread("th", "[Gmail]/Sent Mail", "me@example.com", "Re: Question", "tuesday");
        a.Server.Body(own, "tuesday", null, to: ["Ben Muster <ben@example.com>"]);
        await kit.SyncAsync(a);
        a.Server.Renumber("INBOX");          // the copy's number now names the other mail

        var reply = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={theirs.GmailId}&mode=reply");
        Assert.Contains("value=\"Ben Muster <ben@example.com>\"", reply);
        Assert.Contains("> which day?", reply);
        var after = await kit.PageAsync(a, $"/compose?account={a.Account:D}&mail={own.GmailId}&mode=reply");
        Assert.Contains("value=\"Ben Muster <ben@example.com>\"", after);          // answering one's own mail goes to whom it went
        Assert.Contains("> tuesday", after);

        var b = await kit.PersonAsync("Bert Reply", address: "bert@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(b, $"/compose?account={a.Account:D}&mail={theirs.GmailId}&mode=reply")).StatusCode);
        var missing = await kit.GetAsync(b, $"/compose?account={b.Account:D}&mail={theirs.GmailId}&mode=reply");          // an own account: the mail is not in it
        Assert.Equal((HttpStatusCode.SeeOther, "/?gone=mail"), (missing.StatusCode, missing.Headers.Location!.OriginalString));
    }
}
