using Base.Data;
using Mail.Data.Mailbox;

namespace Mail.Tests.Outbox;

/// <summary>Sending at a server that is not Gmail: Mail files the copy itself, and since nothing else says whether a mail left, one whose answer was lost is never sent a second time.</summary>
public sealed partial class OutboxTests
{
    [Fact]
    public async Task At_another_server_the_copy_goes_into_Sent()
    {
        await using var k = await OutboxKit.StartAsync();
        k.Server.IsGmail = false;
        var id = await k.QueueAsync();

        await k.RoundAsync();

        Assert.Null(await k.RowAsync(id));
        Assert.Equal(Assert.Single(k.Server.Sent).MessageId, Assert.Single(k.Server.Kept).MessageId);
    }

    [Fact]
    public async Task At_another_server_a_mail_whose_answer_was_lost_is_kept_for_the_person_and_not_sent_again()
    {
        await using var k = await OutboxKit.StartAsync();
        k.Server.IsGmail = false;
        k.Server.AfterTaking = (_, _) => throw Fault(SendFault.Unsure, SendReason.Unsure);
        var id = await k.QueueAsync();
        await k.RoundAsync();
        k.Server.AfterTaking = null;

        for (var i = 0; i < 3; i++)
        {
            k.Advance(TimeSpan.FromMinutes(70));
            await k.RoundAsync();
        }

        var row = (await k.RowAsync(id))!;
        Assert.Equal(("failed", SendReason.Unsure), (row.State, row.Reason));
        Assert.Single(k.Server.Tries);
        Assert.Empty(k.Server.Kept);
    }

    private const string LookInSent = "Vielleicht ist die Mail schon raus. Sieh unter „Gesendet“ nach, bevor du sie nochmal sendest.";
    private const string SentSaysNothing = "Vielleicht hat der Empfänger die Mail schon. „Gesendet“ zeigt das bei diesem Postfach nicht. Frag nach oder warte, bevor du sie nochmal sendest.";

    [Fact]
    public async Task At_another_server_the_person_is_not_sent_to_look_into_Sent_for_a_mail_that_may_have_left()
    {
        await using var k = await OutboxKit.StartAsync();
        k.Server.IsGmail = false;
        await k.Data.Write.ExecAsync("update mail_account set kind = 'other' where id = $1", TestContext.Current.CancellationToken, k.Account);
        k.Server.AfterTaking = (_, _) => throw Fault(SendFault.Unsure, SendReason.Unsure);
        var id = await k.QueueAsync();
        await k.RoundAsync();
        k.Server.AfterTaking = null;

        // while it still waits for the look into Sent, and after it was given up
        foreach (var state in new[] { "waiting", "failed" })
        {
            Assert.Equal(state, (await k.RowAsync(id))!.State);
            var (_, html) = await k.GetAsync("/compose?outbox=" + id);
            Assert.Contains(SentSaysNothing, html);
            Assert.DoesNotContain(LookInSent, html);
            k.Advance(TimeSpan.FromMinutes(70));
            await k.RoundAsync();
        }

        Assert.Equal(SentSaysNothing, Assert.Single(await k.NoticesAsync()).Body);
        Assert.Single(k.Server.Tries);
    }

    [Fact]
    public async Task Gmail_keeps_the_word_to_look_into_Sent()
    {
        await using var k = await OutboxKit.StartAsync();
        k.Server.BeforeTaking = (_, _) => throw new MailSendException(SendFault.Final, SendReason.Unsure);
        var id = await k.QueueAsync();
        await k.RoundAsync();

        Assert.Contains(LookInSent, (await k.GetAsync("/compose?outbox=" + id)).Html);
        Assert.Equal(LookInSent, Assert.Single(await k.NoticesAsync()).Body);
    }
}
