using Mail.Tidy;

namespace Mail.Tests.Tidy;

/// <summary>One test per guard (DECISIONS 64): beside a mail that may go stands one that must be kept, and only the first is ever proposed.</summary>
public sealed class GuardTests
{
    private const string May = "may go";

    private static async Task ProposesOnlyTheFreeOneAsync(Func<GroupKit, Task> kept)
    {
        await using var k = await GroupKit.StartAsync();
        k.Ai.Choose = _ => Groups.Offers;
        await k.AddAsync("Free <free@example.com>", May);
        await kept(k);
        await k.LookAsync();
        Assert.Equal([May], Assert.Single(await k.ProposedAsync()).Value);
        Assert.Equal([May], k.Ai.Asked);          // the AI does not even read what is kept
    }

    [Fact]
    public Task A_person_one_has_written_to_is_kept() => ProposesOnlyTheFreeOneAsync(async k =>
    {
        await k.AddAsync("me@example.com", "hello", folder: GroupKit.Sent, to: "Ben <ben@example.com>");
        await k.AddAsync("Ben <ben@example.com>", "from Ben", unsubscribable: true);
    });

    [Fact]
    public Task A_person_one_has_answered_is_kept() => ProposesOnlyTheFreeOneAsync(async k =>
    {
        await k.AddAsync("me@example.com", "Re: question", folder: GroupKit.Sent, to: "other@example.com", thread: "talk");
        await k.AddAsync("Dora <dora@example.com>", "A question", thread: "talk");
    });

    [Fact]
    public Task A_starred_mail_is_kept() => ProposesOnlyTheFreeOneAsync(k => k.AddAsync("Shop <a@example.com>", "starred", starred: true));

    [Fact]
    public Task A_mail_of_the_last_14_days_is_kept() => ProposesOnlyTheFreeOneAsync(k => k.AddAsync("Shop <b@example.com>", "thirteen days old", days: 13));

    [Fact]
    public Task An_open_bill_is_kept() => ProposesOnlyTheFreeOneAsync(k => k.AddAsync("Shop <c@example.com>", "Ihre Rechnung", "Bitte überweisen Sie bis Freitag."));

    [Fact]
    public Task A_mail_of_an_excluded_folder_is_kept() => ProposesOnlyTheFreeOneAsync(async k =>
    {
        await k.AddAsync("Shop <d@example.com>", "in the trash", folder: GroupKit.Trash);
        await k.AddAsync("Shop <d@example.com>", "in spam", folder: GroupKit.Spam);
        await k.AddAsync("Shop <d@example.com>", "a draft", folder: GroupKit.Drafts);
        await k.AddAsync("me@example.com", "a sent one", folder: GroupKit.Sent, to: "someone@example.org");
        var labelled = await k.AddAsync("Shop <e@example.com>", "also in the trash", folder: GroupKit.Label);
        await k.AddAsync("Shop <e@example.com>", "also in the trash", folder: GroupKit.Trash, same: labelled);
    });
}
