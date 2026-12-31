using Base.Core;
using Base.Data;
using Mail.Compose;
using Mail.Data.Mailbox;
using Mail.Outbox;
using Microsoft.Extensions.DependencyInjection;
using static Mail.Tests.Outbox.OutboxKit;

namespace Mail.Tests.Outbox;

/// <summary>The worker of the outbox (DECISIONS 38): a mail leaves exactly once, or the person is told and still has it. Fake mailbox, clock set by hand.</summary>
public sealed partial class OutboxTests
{
    private static MailSendException Fault(SendFault fault, string reason) => new(fault, reason);
    private static readonly OutgoingFile Note = new("notiz.txt", "text/plain", [1, 2, 3]);

    [Fact]
    public async Task A_passing_fault_waits_with_growing_gaps_and_every_try_has_the_same_message_id()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Passing, SendReason.Busy);
        var messageId = (await k.RowAsync(id))!.MessageId;
        foreach (var minutes in new[] { 1, 5, 15, 30, 60, 60 })
        {
            var tries = k.Server.Tries.Count;
            Assert.Equal(0, await k.RoundAsync());
            var row = (await k.RowAsync(id))!;
            Assert.Equal(("waiting", SendReason.Busy, 0), (row.State, row.Reason, row.Unsure));
            Assert.Equal(k.Clock.Now.AddMinutes(minutes), row.Due);
            k.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            await k.RoundAsync();
            Assert.Equal(tries + 1, k.Server.Tries.Count);          // not before its time
            k.Advance(TimeSpan.FromSeconds(1));
        }
        k.Server.BeforeTaking = null;
        Assert.Equal(1, await k.RoundAsync());
        Assert.Single(k.Server.Sent);
        Assert.Equal(7, k.Server.Tries.Count);
        Assert.All(k.Server.Tries, m => Assert.Equal(messageId, m.MessageId));
        Assert.Equal(0, await k.RowsAsync());
        Assert.Empty(await k.NoticesAsync());
    }

    [Fact]
    public async Task A_mailbox_that_cannot_be_reached_is_a_passing_fault()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Factory.Closed[k.Account] = new MailServerException("mail.unreachable", "no");
        await k.RoundAsync();
        var row = (await k.RowAsync(id))!;
        Assert.Equal(("waiting", SendReason.Unreachable), (row.State, row.Reason));
        Assert.Empty(await k.NoticesAsync());
        k.Factory.Closed.Clear();
        k.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await k.RoundAsync());
        Assert.Single(k.Server.Sent);
    }

    [Theory]
    [InlineData(SendReason.Address)]
    [InlineData(SendReason.TooLarge)]
    [InlineData(SendReason.Rejected)]
    [InlineData(SendReason.SignIn)]
    [InlineData("sign_in_at_open")]
    [InlineData(SendReason.Broken)]
    [InlineData(SendReason.NoMailbox)]
    public async Task A_final_fault_fails_at_once_with_its_reason_and_one_notice(string kind)
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync(Letter(files: Note));
        var reason = kind;
        switch (kind)
        {
            case "sign_in_at_open": k.Factory.Closed[k.Account] = new MailServerException("mail.auth_failed", "no"); reason = SendReason.SignIn; break;
            case SendReason.Broken: await k.Data.Write.ExecAsync("update mail_outbox set payload = '{}'::jsonb", CancellationToken.None); break;
            case SendReason.NoMailbox: k.Factory.Accounts.Clear(); break;
            default: k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Final, kind); break;
        }
        await k.RoundAsync();
        var row = (await k.RowAsync(id))!;
        Assert.Equal(("failed", reason, 1), (row.State, row.Reason, row.Attempts));
        Assert.Empty(k.Server.Sent);
        var notice = Assert.Single(await k.NoticesAsync());
        Assert.Equal("Mail nicht gesendet", notice.Title);
        Assert.NotEmpty(notice.Body);
        Assert.Equal("/compose?outbox=" + id.ToString("D"), notice.Link);
        k.Advance(TimeSpan.FromDays(2));
        var tried = k.Server.Tries.Count;
        await k.RoundAsync();
        Assert.Equal(tried, k.Server.Tries.Count);
        Assert.Single(await k.NoticesAsync());
        Assert.Equal(1, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_outbox where cardinality(files) = 1", CancellationToken.None));          // the row keeps its file
    }

    [Fact]
    public async Task After_24_hours_of_passing_faults_it_is_final_with_one_notice()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Passing, SendReason.Unreachable);
        var first = k.Clock.Now;
        await k.RoundAsync();
        while ((await k.RowAsync(id))!.State == "waiting")
        {
            k.Clock.Now = (await k.RowAsync(id))!.Due;
            await k.RoundAsync();
            Assert.True(k.Clock.Now <= first.AddHours(24));
        }
        Assert.Equal(first.AddHours(24), k.Clock.Now);
        Assert.Equal(("failed", SendReason.Unreachable), ((await k.RowAsync(id))!.State, (await k.RowAsync(id))!.Reason));
        k.Advance(TimeSpan.FromHours(5));
        await k.RoundAsync();
        Assert.Single(await k.NoticesAsync());
    }

    /// <summary>The app stops in the middle of the hand-over: the token of the round fires while the server is called.</summary>
    private static async Task StopDuringSendAsync(OutboxKit k, bool afterTheServerTookIt)
    {
        using var stopping = new CancellationTokenSource();
        Func<OutgoingMail, CancellationToken, Task> stop = (_, _) => { stopping.Cancel(); throw new OperationCanceledException(stopping.Token); };
        if (afterTheServerTookIt) k.Server.AfterTaking = stop; else k.Server.BeforeTaking = stop;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => k.Worker.RunOnceAsync(stopping.Token));
        k.Server.AfterTaking = k.Server.BeforeTaking = null;
        k.Advance(TimeSpan.FromSeconds(5));
        k.Restart();
    }

    [Fact]
    public async Task A_stop_after_the_server_took_the_mail_does_not_send_it_twice()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        await StopDuringSendAsync(k, afterTheServerTookIt: true);
        Assert.Equal(("waiting", 1), ((await k.RowAsync(id))!.State, (await k.RowAsync(id))!.Unsure));
        Assert.Equal(1, await k.RoundAsync());
        k.Advance(TimeSpan.FromHours(1));
        await k.RoundAsync();
        Assert.Single(k.Server.Sent);
        Assert.Single(k.Server.Tries);
        Assert.Equal(0, await k.RowsAsync());
        Assert.Empty(await k.NoticesAsync());
    }

    [Fact]
    public async Task A_row_another_process_is_sending_is_left_alone_until_it_is_old_and_then_Sent_is_asked()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        await k.Data.Write.ExecAsync("update mail_outbox set state = 'sending', attempts = 1, first_try = $2, started = $2 where id = $1", TestContext.Current.CancellationToken, id, k.Clock.Now);
        k.Restart();                                                                    // the new version starts while the old one still hands the mail over
        k.Advance(TimeSpan.FromMinutes(5));
        await k.RoundAsync();
        Assert.Equal("sending", (await k.RowAsync(id))!.State);
        Assert.Empty(k.Server.Tries);
        k.Advance(TimeSpan.FromMinutes(6));                                            // nobody came back: killed
        await k.RoundAsync();
        Assert.Equal(1, k.Server.Looks);
        Assert.Empty(k.Server.Tries);
    }

    [Fact]
    public async Task A_mail_that_stays_uncertain_goes_again_once_and_is_then_the_persons_decision()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Unsure, SendReason.Unsure);          // every try breaks, and Sent never shows the mail
        for (var i = 0; i < 40 && (await k.RowAsync(id))!.State == "waiting"; i++)
        {
            await k.RoundAsync();
            if ((await k.RowAsync(id))!.State == "waiting") k.Clock.Now = (await k.RowAsync(id))!.Due;
        }
        Assert.Equal(("failed", SendReason.Unsure), ((await k.RowAsync(id))!.State, (await k.RowAsync(id))!.Reason));
        Assert.Equal(2, k.Server.Tries.Count);
        Assert.Single(await k.NoticesAsync());
    }

    [Fact]
    public async Task The_same_form_sent_twice_is_one_mail()
    {
        await using var k = await OutboxKit.StartAsync();
        var letter = OutboxKit.Letter() with { Key = Guid.NewGuid() };
        Assert.Equal(await k.QueueAsync(letter), await k.QueueAsync(letter));
        Assert.Equal(1, await k.RowsAsync());
    }

    [Fact]
    public async Task While_Mail_looks_into_Sent_the_person_cannot_send_a_second_copy()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        await k.Data.Write.ExecAsync("update mail_outbox set unsure = 1, reason = 'unsure' where id = $1", TestContext.Current.CancellationToken, id);
        var again = await k.RunAsync(k.Svc<RequeueSend>(), new OutboxEdit(id, OutboxKit.Letter(), []));
        Assert.Equal("mail.outbox_looking", again.Error!.Code);
        Assert.Equal(1, await k.RowsAsync());
    }

    [Fact]
    public async Task A_stop_before_the_server_took_the_mail_sends_it_once_after_two_looks()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        await StopDuringSendAsync(k, afterTheServerTookIt: false);
        await k.RoundAsync();
        var row = (await k.RowAsync(id))!;
        Assert.Equal(("waiting", SendReason.Unsure, 2), (row.State, row.Reason, row.Unsure));
        Assert.Equal(k.Clock.Now.AddMinutes(2), row.Due);
        Assert.Empty(k.Server.Sent);
        await k.RoundAsync();
        Assert.Equal(1, k.Server.Looks);
        k.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await k.RoundAsync());
        Assert.Equal(2, k.Server.Looks);
        Assert.Single(k.Server.Sent);
        Assert.Equal(row.MessageId, k.Server.Sent[0].MessageId);
        Assert.Equal(0, await k.RowsAsync());
    }

    [Fact]
    public async Task A_connection_that_broke_after_the_server_took_the_mail_ends_with_the_look_into_sent()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.AfterTaking = (_, _) => throw new IOException("broke");
        await k.RoundAsync();
        var row = (await k.RowAsync(id))!;
        Assert.Equal(("waiting", SendReason.Unsure, 1), (row.State, row.Reason, row.Unsure));
        k.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await k.RoundAsync());
        Assert.Single(k.Server.Tries);
        Assert.Equal(0, await k.RowsAsync());
        Assert.Empty(await k.NoticesAsync());
    }

    [Theory]
    [InlineData(true)]          // the mailbox does not open
    [InlineData(false)]         // it opens, but Sent cannot be asked
    public async Task While_it_is_not_certain_and_Sent_cannot_be_asked_nothing_is_sent(bool shut)
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Unsure, SendReason.Unsure);
        await k.RoundAsync();
        k.Server.BeforeTaking = null;
        if (shut) k.Factory.Closed[k.Account] = new MailServerException("mail.auth_failed", "no"); else k.Server.LookFault = new MailServerException("mail.unreachable", "no");
        var first = k.Clock.Now;
        while ((await k.RowAsync(id))!.State == "waiting")
        {
            k.Clock.Now = (await k.RowAsync(id))!.Due;
            await k.RoundAsync();
        }
        Assert.True(k.Clock.Now >= first.AddHours(23));
        Assert.Empty(k.Server.Sent);
        Assert.Single(k.Server.Tries);
        Assert.Equal(("failed", SendReason.Unsure), ((await k.RowAsync(id))!.State, (await k.RowAsync(id))!.Reason));
        Assert.Contains("Vielleicht ist die Mail schon raus", Assert.Single(await k.NoticesAsync()).Body);
    }

    [Fact]
    public async Task Two_workers_never_take_the_same_row()
    {
        await using var k = await OutboxKit.StartAsync();
        await k.QueueAsync();
        var other = k.NewWorker();
        var taken = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        k.Server.BeforeTaking = async (_, _) => { taken.TrySetResult(); await go.Task; };
        var one = k.Worker.RunOnceAsync(CancellationToken.None);
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, await other.RunOnceAsync(CancellationToken.None));
        go.SetResult();
        Assert.Equal(1, await one);
        Assert.Single(k.Server.Tries);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(done());
    }

    [Fact]
    public async Task A_mailbox_or_a_mail_that_hangs_holds_up_no_other()
    {
        await using var k = await OutboxKit.StartAsync();
        var slow = (await k.Kit.AddAccountAsync(k.Person, "slow@example.com", "Langsam")).Id;
        k.Factory.Connect(k.Person, slow);
        var never = new TaskCompletionSource();
        k.Factory.Hanging[slow] = never;
        var stuck = await k.QueueAsync(Letter("to the slow mailbox") with { AccountId = slow });
        await k.QueueAsync(Letter("a mail that hangs") with { AccountId = k.Account });
        await k.QueueAsync(Letter("a mail that goes") with { AccountId = k.Account });
        k.Server.BeforeTaking = async (m, _) => { if (m.Subject == "a mail that hangs") await never.Task; };

        var round = k.Worker.RunOnceAsync(CancellationToken.None);
        await UntilAsync(() => { lock (k.Server.Sent) return k.Server.Sent.Any(m => m.Subject == "a mail that goes"); });
        Assert.False(round.IsCompleted);
        Assert.Equal("sending", (await k.RowAsync(stuck))!.State);
        never.SetResult();
        Assert.Equal(3, await round);
    }

    [Fact]
    public async Task A_mailbox_that_never_answers_runs_into_its_time_limit()
    {
        await using var k = await OutboxKit.StartAsync();
        k.Factory.Hanging[k.Account] = new TaskCompletionSource();
        var id = await k.QueueAsync();
        var worker = new OutboxWorker(k.Data, new ServiceCollection().AddSingleton<IMailServerFactory>(k.Factory).BuildServiceProvider(), k.Svc<OutboxNotice>(), k.Clock, k.Log) { OpenLimit = TimeSpan.FromMilliseconds(100) };
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(("waiting", SendReason.Unreachable), ((await k.RowAsync(id))!.State, (await k.RowAsync(id))!.Reason));
    }

    [Fact]
    public async Task Undo_is_refused_once_the_mail_has_been_tried()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync();
        k.Server.BeforeTaking = (_, _) => throw Fault(SendFault.Passing, SendReason.Busy);
        await k.RoundAsync();
        var undo = await k.RunAsync(new UndoSend(k.Clock), id);
        Assert.Equal("mail.undo_gone", undo.Error!.Code);
        Assert.NotNull(await k.RowAsync(id));
    }

    [Fact]
    public async Task The_notice_and_the_log_hold_nothing_of_the_mail()
    {
        await using var k = await OutboxKit.StartAsync();
        var id = await k.QueueAsync(Letter("SECRET-SUBJECT", "SECRET-TEXT", "secret.person@example.com", new OutgoingFile("SECRET-file.pdf", "application/pdf", [9])));
        var loud = new InvalidOperationException("secret.person@example.com SECRET-SUBJECT SECRET-TEXT");
        k.Server.BeforeTaking = (_, _) => throw loud;          // not sorted: not certain
        await k.RoundAsync();
        k.Server.LookFault = loud;
        while ((await k.RowAsync(id))!.State == "waiting")
        {
            k.Clock.Now = (await k.RowAsync(id))!.Due;
            await k.RoundAsync();
        }
        var notice = Assert.Single(await k.NoticesAsync());
        var told = notice.Title + " " + notice.Body + " " + notice.Link + " " + string.Join(' ', k.Log.All);
        Assert.NotEmpty(k.Log.All);
        Assert.DoesNotContain("secret", told, StringComparison.OrdinalIgnoreCase);
    }
}
