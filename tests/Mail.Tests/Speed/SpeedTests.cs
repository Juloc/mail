using System.Diagnostics;
using System.Net;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Reading;
using Mail.Sync;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Speed;

/// <summary>
/// What a person waits for, on a mailbox of the owner's size (38,573 mails, 54 folders, 3 accounts) with a server that answers each question after 150 ms and each sign-in after 1.5 s.
/// Measured before this change on the same server: opening a 3-mail conversation 9.1 s, 1 sign-in, 37 questions; a search over three accounts 12.6 s, 3 sign-ins, 51 questions.
/// </summary>
public sealed class SpeedTests
{
    private static async Task ReadyAsync(SpeedKit s, int account = 0)
    {
        var sessions = s.Kit.App.Services.GetRequiredService<MailSessions>();
        await using var server = await sessions.OpenAsync(s.Owner, s.Accounts[account], default);
        await server!.RolesAsync(default);
    }

    private static Task<Base.Core.Result<Conversation>> OpenAsync(SpeedKit s, GmailMail mail, bool mark = false) =>
        s.RunAsync(sp => sp.GetRequiredService<ReadConversation>(), new ConversationQuery(s.Accounts[0], mail.MsgId.ToString(), MarkRead: mark));

    private static Task DrainedAsync(SpeedKit s) => s.Kit.App.Services.GetRequiredService<ReadMarks>().DrainedAsync();

    [Fact]
    public async Task A_page_of_conversations_of_the_large_mailbox_is_quick()
    {
        await using var s = await SpeedKit.StartAsync();

        async Task<(long Ms, Mail.Inbox.MailList List)> PageAsync(bool threads, int page)
        {
            var best = long.MaxValue;
            Mail.Inbox.MailList? list = null;
            for (var i = 0; i < 4; i++)
            {
                var watch = Stopwatch.StartNew();
                list = (await s.RunAsync(sp => sp.GetRequiredService<Mail.Inbox.ListMail>(), new Mail.Inbox.MailQuery("inbox", Page: page, Threads: threads))).Value;
                best = Math.Min(best, watch.ElapsedMilliseconds);
            }
            return (best, list!);
        }

        foreach (var threads in new[] { false, true })
        {
            var first = await PageAsync(threads, 1);
            var late = await PageAsync(threads, 100);
            var said = $"{(threads ? "conversations" : "mails")}: {first.List.Total} rows, page 1 {first.Ms} ms, page {late.List.Number} {late.Ms} ms";
            TestContext.Current.TestOutputHelper!.WriteLine(said);
            if (Environment.GetEnvironmentVariable("MAIL_SPEED_FILE") is { Length: > 0 } file) await File.AppendAllTextAsync(file, said + "\n");
            Assert.Equal(50, first.List.Items.Items.Count);
            Assert.True(first.Ms < 1000 && late.Ms < 1000, said);
        }
    }

    [Fact]
    public async Task Opening_takes_few_questions_and_under_a_second_and_a_half_and_the_second_time_none()
    {
        await using var s = await SpeedKit.StartAsync();
        await ReadyAsync(s);
        s.Imap.Reset();

        var watch = Stopwatch.StartNew();
        var opened = await OpenAsync(s, s.Thread[0]);
        var took = watch.Elapsed;

        Assert.True(opened.Ok);
        Assert.Equal(3, opened.Value.Mails.Count);
        Assert.Contains("needle", opened.Value.Mails[0].Text);
        Assert.Equal(0, s.Imap.SignIns);
        Assert.InRange(s.Imap.Commands, 1, 8);
        Assert.True(took < TimeSpan.FromSeconds(1.5), $"opening took {took.TotalSeconds:0.00} s");
        TestContext.Current.TestOutputHelper!.WriteLine($"open on a ready connection: {took.TotalSeconds:0.00} s, {s.Imap.Commands} questions");

        s.Imap.Reset();
        watch.Restart();
        var again = await OpenAsync(s, s.Thread[0]);
        TestContext.Current.TestOutputHelper!.WriteLine($"open again: {watch.Elapsed.TotalSeconds:0.00} s, {s.Imap.Commands} questions");
        Assert.True(again.Ok);
        Assert.Equal(3, again.Value.Mails.Count);
        Assert.Equal(0, s.Imap.SignIns);
        Assert.Equal(0, s.Imap.Commands);
    }

    [Fact]
    public async Task Without_a_ready_connection_the_opening_signs_in_once_and_the_next_mail_does_not()
    {
        await using var s = await SpeedKit.StartAsync();
        var watch = Stopwatch.StartNew();
        Assert.True((await OpenAsync(s, s.Thread[0])).Ok);
        TestContext.Current.TestOutputHelper!.WriteLine($"cold open: {watch.Elapsed.TotalSeconds:0.00} s, {s.Imap.SignIns} sign-ins, {s.Imap.Commands} questions");
        Assert.Equal(1, s.Imap.SignIns);

        var other = s.Imap.Boxes[SpeedKit.Addresses[0]].Folders["INBOX"].Mails.Values.First();
        s.Imap.Reset();
        Assert.True((await OpenAsync(s, other)).Ok);
        Assert.Equal(0, s.Imap.SignIns);
    }

    [Fact]
    public async Task A_list_page_makes_the_connections_ready_and_the_newest_inbox_mail_is_immediate()
    {
        await using var s = await SpeedKit.StartAsync();
        var page = await s.Kit.Client.SendAsync(s.Kit.Get("/", s.Token));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        await s.Kit.App.Services.GetRequiredService<MailWarmup>().DrainedAsync();
        var sessions = s.Kit.App.Services.GetRequiredService<MailSessions>();
        Assert.All(s.Accounts, a => Assert.True(sessions.Ready(s.Owner, a) >= 1));

        s.Imap.Reset();
        var watch = Stopwatch.StartNew();
        var opened = await OpenAsync(s, s.Thread[0]);
        TestContext.Current.TestOutputHelper!.WriteLine($"open after a list page: {watch.Elapsed.TotalSeconds:0.00} s, {s.Imap.Commands} questions");
        Assert.True(opened.Ok);
        Assert.Equal(0, s.Imap.SignIns);
        Assert.InRange(s.Imap.Commands, 0, 8);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task A_list_page_also_keeps_the_conversations_so_opening_one_asks_nothing()
    {
        await using var s = await SpeedKit.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await s.Kit.Client.SendAsync(s.Kit.Get("/", s.Token))).StatusCode);
        await s.Kit.App.Services.GetRequiredService<MailWarmup>().DrainedAsync();

        s.Imap.Reset();
        var opened = await OpenAsync(s, s.Thread[0]);

        Assert.True(opened.Ok);
        Assert.Equal(3, opened.Value.Mails.Count);          // the archived one without a label too
        Assert.Equal(0, s.Imap.Commands);
        Assert.Equal(0, s.Imap.SignIns);
    }

    [Fact]
    public async Task Three_accounts_are_searched_at_once_in_under_two_seconds()
    {
        await using var s = await SpeedKit.StartAsync();
        for (var i = 0; i < 3; i++) await ReadyAsync(s, i);
        s.Imap.Reset();

        var watch = Stopwatch.StartNew();
        var found = await s.RunAsync(sp => sp.GetRequiredService<ListMail>(), new MailQuery("inbox", Search: "needle"));
        var took = watch.Elapsed;

        Assert.True(found.Ok);
        Assert.Null(found.Value.Missing);
        Assert.True(found.Value.Items.Items.Count > 20);
        Assert.Contains(found.Value.Items.Items, r => r.GmailId == s.Thread[2].MsgId.ToString());
        Assert.Equal(3, found.Value.Items.Items.Select(r => r.AccountId).Distinct().Count());
        Assert.Equal(0, s.Imap.SignIns);
        Assert.True(took < TimeSpan.FromSeconds(2), $"the search took {took.TotalSeconds:0.00} s");
        TestContext.Current.TestOutputHelper!.WriteLine($"search over 3 accounts: {took.TotalSeconds:0.00} s, {s.Imap.Commands} questions");
    }

    [Fact]
    public async Task The_filters_of_a_search_are_part_of_Gmails_question_so_fifty_hits_are_fifty_hits()
    {
        await using var s = await SpeedKit.StartAsync();
        var found = await s.RunAsync(sp => sp.GetRequiredService<ListMail>(), new MailQuery("inbox", Search: "topic5", States: [MailQuery.Unread], Accounts: [s.Accounts[0]]));
        Assert.True(found.Ok);
        Assert.Null(found.Value.Missing);
        Assert.Equal(50, found.Value.Items.Items.Count);
        Assert.All(found.Value.Items.Items, r => Assert.False(r.Seen));
        lock (s.Imap.Log) Assert.Contains(s.Imap.Log, l => l.Contains("X-GM-RAW") && l.Contains("is:unread"));

        // Mail's own copy takes the words as words: a "%" finds no mail, and every word has to be in one of them
        var none = await s.RunAsync(sp => sp.GetRequiredService<ListMail>(), new MailQuery("inbox", Search: "%", Accounts: [s.Accounts[0]]));
        Assert.Empty(none.Value.Items.Items);
        var both = await s.RunAsync(sp => sp.GetRequiredService<ListMail>(), new MailQuery("inbox", Search: "meeting answer", Accounts: [s.Accounts[0]]));
        Assert.Equal([s.Thread[1].MsgId.ToString()], both.Value.Items.Items.Select(r => r.GmailId));
    }

    [Fact]
    public async Task A_slow_Gmail_still_gets_a_page_within_five_seconds()
    {
        await using var s = await SpeedKit.StartAsync();
        for (var i = 0; i < 3; i++) await ReadyAsync(s, i);
        s.Imap.CommandDelay = TimeSpan.FromSeconds(10);

        var watch = Stopwatch.StartNew();
        var response = await s.Kit.Client.SendAsync(s.Kit.Get($"/mail/{s.Accounts[0]:D}/{s.Thread[0].MsgId}", s.Token));
        var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the mail page took {watch.Elapsed.TotalSeconds:0.00} s");
        Assert.Contains("The first question about the meeting.", page);
        Assert.Contains($"href=\"/mail/{s.Accounts[0]:D}/{s.Thread[0].MsgId}\"", page);

        watch.Restart();
        response = await s.Kit.Client.SendAsync(s.Kit.Get("/?q=needle", s.Token));
        page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5.5), $"the search took {watch.Elapsed.TotalSeconds:0.00} s");
        Assert.Contains("Box 1, Box 2, Box 3", page);          // says whose Gmail is missing
        Assert.Contains("needle", page);                        // Mail's own hits are there
    }

    [Fact]
    public async Task A_dropped_connection_is_replaced_without_the_person_noticing()
    {
        await using var s = await SpeedKit.StartAsync();
        await ReadyAsync(s);
        s.Imap.DropConnections();
        s.Imap.Reset();

        var opened = await OpenAsync(s, s.Thread[0]);

        Assert.True(opened.Ok);
        Assert.False(opened.Value.Slow);
        Assert.Equal(3, opened.Value.Mails.Count);
        Assert.Equal(1, s.Imap.SignIns);
    }

    [Fact]
    public async Task Two_openings_of_one_account_at_once_share_at_most_two_connections()
    {
        await using var s = await SpeedKit.StartAsync();
        await ReadyAsync(s);
        var inbox = s.Imap.Boxes[SpeedKit.Addresses[0]].Folders["INBOX"].Mails.Values.Take(4).ToList();

        var opened = await Task.WhenAll(inbox.Select(m => OpenAsync(s, m)));

        Assert.All(opened, o => Assert.True(o.Ok, o.Ok ? "" : o.Error!.Code));
        Assert.All(opened, o => Assert.False(o.Value.Slow, "a page showed Mail's copy"));
        for (var i = 0; i < inbox.Count; i++) Assert.Contains($"mail {inbox[i].Text.Split(' ')[4]} ", opened[i].Value.Mails.Single().Text + " ");
        Assert.InRange(s.Imap.SignIns, 1, 2);          // the one made ready and at most one more
        Assert.InRange(s.Imap.Open, 1, MailSessions.PerAccount);
    }

    [Fact]
    public async Task Two_people_at_once_see_only_their_own_mail_and_nobody_leases_anothers_account()
    {
        await using var s = await SpeedKit.StartAsync();
        var (other, token) = await s.Kit.AddPersonAsync("Olga Other", "member");
        var box = s.Imap.Account("olga@example.com");
        var hers = box.Add("INBOX", "Cleo <cleo@example.com>", "Hers", "Only for Olga.");
        var account = await s.Kit.App.Services.GetRequiredService<AccountStore>().AddAsync(other, new AccountDetails("Olga", "olga@example.com", "127.0.0.1", s.Imap.Port, "127.0.0.1", 465), GmailImap.Password, null, default);
        var sessions = s.Kit.App.Services.GetRequiredService<MailSessions>();
        await ReadyAsync(s);

        var both = await Task.WhenAll(
            s.Kit.Client.SendAsync(s.Kit.Get($"/mail/{s.Accounts[0]:D}/{s.Thread[0].MsgId}", s.Token)),
            s.Kit.Client.SendAsync(s.Kit.Get($"/mail/{account.Id:D}/{hers.MsgId}", token)),
            s.Kit.Client.SendAsync(s.Kit.Get($"/mail/{s.Accounts[0]:D}/{s.Thread[0].MsgId}", token)));

        Assert.Contains("meeting", await both[0].Content.ReadAsStringAsync());
        Assert.Contains("Only for Olga.", await both[1].Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, both[2].StatusCode);
        Assert.Null(await sessions.OpenAsync(other, s.Accounts[0], default));
    }

    [Fact]
    public async Task A_removed_mailbox_or_another_password_drops_the_ready_connections_and_the_kept_texts()
    {
        await using var s = await SpeedKit.StartAsync();
        var sessions = s.Kit.App.Services.GetRequiredService<MailSessions>();
        var memory = s.Kit.App.Services.GetRequiredService<MailMemory>();
        var store = s.Kit.App.Services.GetRequiredService<AccountStore>();
        Assert.True((await OpenAsync(s, s.Thread[0])).Ok);
        Assert.NotNull(memory.Get(s.Owner, s.Accounts[0], s.Thread[0].MsgId.ToString()));
        Assert.Equal(1, sessions.Ready(s.Owner, s.Accounts[0]));
        await ReadyAsync(s, 1);

        await store.UpdateAsync(s.Owner, s.Accounts[1], new AccountDetails("Box 2", SpeedKit.Addresses[1], "127.0.0.1", s.Imap.Port, "127.0.0.1", 465), "another-password", null, default);
        Assert.Equal(0, sessions.Ready(s.Owner, s.Accounts[1]));
        await Assert.ThrowsAsync<MailServerException>(() => sessions.OpenAsync(s.Owner, s.Accounts[1], default));

        await store.DeleteAsync(s.Owner, s.Accounts[0], default);
        Assert.Equal(0, sessions.Ready(s.Owner, s.Accounts[0]));
        Assert.Null(memory.Get(s.Owner, s.Accounts[0], s.Thread[0].MsgId.ToString()));
        Assert.Null(await sessions.OpenAsync(s.Owner, s.Accounts[0], default));
        Assert.False((await OpenAsync(s, s.Thread[0])).Ok);
    }

    [Fact]
    public async Task Marking_as_read_does_not_hold_up_the_page_while_a_sync_round_holds_the_folder()
    {
        await using var s = await SpeedKit.StartAsync();
        await ReadyAsync(s);
        var round = s.Kit.App.Services.GetRequiredService<SyncRound>();
        var mail = s.Thread[0];
        mail.Seen = false;
        await s.Db.ExecAsync("update mail_header set seen = false where gmail_id = $1", default, mail.MsgId.ToString());
        var held = await round.HoldAsync(s.Accounts[0], ["INBOX"], default);

        var watch = Stopwatch.StartNew();
        var opened = await OpenAsync(s, mail, mark: true);
        Assert.True(opened.Ok);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"opening took {watch.Elapsed.TotalSeconds:0.00} s");
        Assert.False(mail.Seen);                                                  // the server waits for the round
        Assert.True(await SeenAsync(s, mail));                                    // Mail's copy says read at once
        await Task.Delay(1000);
        Assert.False(mail.Seen);

        held.Dispose();
        await DrainedAsync(s);
        Assert.True(mail.Seen);
        Assert.True(s.Thread[2].Seen);          // the archived mail of the conversation too
        Assert.True(await SeenAsync(s, mail));
    }

    private static async Task<bool> SeenAsync(SpeedKit s, GmailMail mail) =>
        (await s.Db.QueryAsync("select seen from mail_header where gmail_id = $1", r => r.GetBoolean(0), default, mail.MsgId.ToString())).Single();
}
