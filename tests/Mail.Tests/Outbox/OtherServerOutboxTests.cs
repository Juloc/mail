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
}
