using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>"Ab jetzt immer" (DECISIONS 61): new inbox mail is moved by the rules, never a person's, and what a rule did is taken back like any run.</summary>
public sealed class RuleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Shop = "Shop <news@example.com>";

    private static Task ApplyAsync(GroupKit k) => k.Kit.App.Services.GetRequiredService<RuleRunner>().ApplyAsync(k.Owner, k.Account, Ct);

    private static async Task<Guid> SaveAsync(GroupKit k, SaveRuleInput input)
    {
        var saved = await k.CallAsync<SaveTidyRule, SaveRuleInput, RuleSaved>(input);
        Assert.True(saved.Ok, saved.Error?.Code);
        return saved.Value.Id;
    }

    private static async Task<IReadOnlyList<RuleView>> RulesAsync(GroupKit k, string? session = null) => (await k.CallAsync<ReadTidyRules, None, RulesView>(new None(), session)).Value.Rules;

    /// <summary>A mail that arrives now (after the rules were made).</summary>
    private static async Task<string> ArriveAsync(GroupKit k, string from, string subject, string snippet = "made-up text", bool unsubscribable = true, bool starred = false, string? thread = null)
    {
        var id = await k.AddAsync(from, subject, snippet, days: 0, unsubscribable: unsubscribable, starred: starred, thread: thread);
        await k.Data.Write.ExecAsync("update mail_header set arrived = now(), unsub = null where owner_id = $1 and gmail_id = $2", Ct, k.Owner, id);
        return id;
    }

    [Fact]
    public async Task A_group_rule_moves_new_mail_only_and_says_its_new_senders()
    {
        await using var k = await GroupKit.StartAsync();
        var old = await k.AddAsync(Shop, "Old news", unsubscribable: true);
        await k.LookAsync();
        var rule = await SaveAsync(k, new SaveRuleInput(Groups.Newsletters));

        var same = await ArriveAsync(k, Shop, "News of today");
        var fresh = await ArriveAsync(k, "Fresh <fresh@example.com>", "Hello readers");
        await ApplyAsync(k);
        await ApplyAsync(k);          // nothing twice

        Assert.Equal([GroupKit.All], k.Where(same));
        Assert.Equal([GroupKit.All], k.Where(fresh));
        Assert.Equal([GroupKit.Inbox], k.Where(old));
        Assert.Equal(2, k.Server.Moves.Count);
        var view = Assert.Single(await RulesAsync(k));
        Assert.Equal((rule, Groups.Newsletters, TargetKind.Archive), (view.Id, view.Group, view.Target.Target));
        Assert.Equal([("fresh@example.com", false, true), ("news@example.com", false, false)], view.Senders.Select(s => (s.Address, s.Out, s.New)));
        Assert.Equal(2, view.Last!.Moved);
        Assert.Equal(2, Assert.Single(view.Week).Moved);
        await k.CallAsync<SeenTidyRules, None, None>(new None());
        Assert.DoesNotContain((await RulesAsync(k))[0].Senders, s => s.New);
    }

    [Fact]
    public async Task A_rule_never_touches_mail_of_a_person_or_what_must_be_kept()
    {
        await using var k = await GroupKit.StartAsync();
        await k.AddAsync("me@example.com", "hi", folder: GroupKit.Sent, to: "ben@example.com");
        await k.AddAsync("me@example.com", "Re: question", folder: GroupKit.Sent, to: "x@example.com", thread: "talk");
        await k.AddAsync("Dora <dora@example.com>", "A question", thread: "talk");
        await SaveAsync(k, new SaveRuleInput(Groups.Newsletters));
        await SaveAsync(k, new SaveRuleInput(Senders: ["ben@example.com", "dora@example.com", "shop@example.com", "no@example.com"]));
        await k.CallAsync<RefuseTidy, RefusalInput, Refusal>(new RefusalInput(Groups.Offers, "no@example.com"));

        var written = await ArriveAsync(k, "Ben <ben@example.com>", "News from me");
        var answered = await ArriveAsync(k, "Dora <dora@example.com>", "Another thing", unsubscribable: false);
        var starred = await ArriveAsync(k, "Shop <shop@example.com>", "Starred", starred: true);
        var bill = await ArriveAsync(k, "Shop <shop@example.com>", "Ihre Rechnung", "Bitte überweisen Sie bis Freitag.");
        var refused = await ArriveAsync(k, "No <no@example.com>", "News");
        var free = await ArriveAsync(k, "Shop <shop@example.com>", "Plain notice", unsubscribable: false);
        await ApplyAsync(k);

        foreach (var id in new[] { written, answered, starred, bill, refused }) Assert.Equal([GroupKit.Inbox], k.Where(id));
        Assert.Equal([GroupKit.All], k.Where(free));          // a young mail: rules do not wait 14 days
    }

    [Fact]
    public async Task A_senders_own_rule_wins_and_a_sender_can_be_taken_out_of_a_group_rule()
    {
        await using var k = await GroupKit.StartAsync();
        var group = await SaveAsync(k, new SaveRuleInput(Groups.Newsletters));
        var own = await SaveAsync(k, new SaveRuleInput(Senders: ["News@example.com"], Target: TargetKind.Trash));
        Assert.True((await k.CallAsync<SetTidyRuleSender, RuleSenderInput, None>(new RuleSenderInput(group, "Out@example.com", true))).Ok);

        var mine = await ArriveAsync(k, Shop, "News");
        var left = await ArriveAsync(k, "Out <out@example.com>", "News");
        var other = await ArriveAsync(k, "Other <other@example.com>", "News");
        await ApplyAsync(k);

        Assert.Equal([GroupKit.Trash], k.Where(mine));
        Assert.Equal([GroupKit.Inbox], k.Where(left));
        Assert.Equal([GroupKit.All], k.Where(other));

        // saved again the group rule changes its target; a sender gone from its own rule ends that rule
        Assert.Equal(group, await SaveAsync(k, new SaveRuleInput(Groups.Newsletters, Target: TargetKind.Trash)));
        Assert.True((await k.CallAsync<SetTidyRuleSender, RuleSenderInput, None>(new RuleSenderInput(own, "news@example.com", true))).Ok);
        var view = Assert.Single(await RulesAsync(k));
        Assert.Equal((group, TargetKind.Trash), (view.Id, view.Target.Target));
    }

    [Fact]
    public async Task What_a_rule_moved_is_taken_back_and_stays()
    {
        await using var k = await GroupKit.StartAsync();
        var rule = await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        var id = await ArriveAsync(k, Shop, "News");
        await ApplyAsync(k);
        var run = (await RulesAsync(k))[0].Last!;

        Assert.True((await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Run)).Ok);
        await k.WorkAsync();
        await ApplyAsync(k);

        Assert.Equal([GroupKit.Inbox], k.Where(id));
        var next = await ArriveAsync(k, Shop, "More news");
        await ApplyAsync(k);
        Assert.Equal([GroupKit.All], k.Where(next));
        Assert.NotEqual(run.Run, (await RulesAsync(k))[0].Last!.Run);
        Assert.True((await k.CallAsync<DeleteTidyRule, Guid, None>(rule)).Ok);
        Assert.Empty(await RulesAsync(k));
    }

    [Fact]
    public async Task A_rule_whose_move_failed_is_tried_again_with_the_next_mail()
    {
        await using var k = await GroupKit.StartAsync();
        await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        var first = await ArriveAsync(k, Shop, "News");
        k.Server.FailWrites = true;
        await ApplyAsync(k);
        k.Server.FailWrites = false;
        Assert.Equal([GroupKit.Inbox], k.Where(first));
        await ApplyAsync(k);
        Assert.Equal([GroupKit.All], k.Where(first));
    }

    [Fact]
    public async Task The_sync_runs_the_rules_as_soon_as_the_mail_is_in_the_copy()
    {
        await using var k = await GroupKit.StartAsync();
        await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        var id = k.Server.Add(GroupKit.Inbox, Shop, "Fresh from the server", "made-up text", date: DateTimeOffset.UtcNow.AddSeconds(5)).GmailId;

        await ActivatorUtilities.CreateInstance<Mail.Sync.SyncWorker>(k.Kit.App.Services).RunOnceAsync(Ct);

        Assert.Equal([GroupKit.All], k.Where(id));
    }

    [Fact]
    public async Task Rules_belong_to_one_person()
    {
        await using var k = await GroupKit.StartAsync();
        var (_, session) = await k.Kit.AddPersonAsync("Ben Test", "member");
        var rule = await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        Assert.Empty(await RulesAsync(k, session));
        Assert.Equal("tidy.rule_not_found", (await k.CallAsync<DeleteTidyRule, Guid, None>(rule, session)).Error!.Code);
        Assert.Equal("tidy.rule_not_found", (await k.CallAsync<SetTidyRuleTarget, RuleTargetInput, None>(new RuleTargetInput(rule, TargetKind.Trash), session)).Error!.Code);
        Assert.Equal("tidy.rule_not_found", (await k.CallAsync<SetTidyRuleSender, RuleSenderInput, None>(new RuleSenderInput(rule, "a@example.com", true), session)).Error!.Code);
        Assert.Equal("mail.no_such_folder", (await k.CallAsync<SaveTidyRule, SaveRuleInput, RuleSaved>(new SaveRuleInput(Senders: ["a@example.com"], Target: TargetKind.Folder, Folder: "Familie"), session)).Error!.Code);
        foreach (var wrong in new[] { new SaveRuleInput(), new SaveRuleInput(Groups.Offers, ["a@example.com"]), new SaveRuleInput("all") })
            Assert.False((await k.CallAsync<SaveTidyRule, SaveRuleInput, RuleSaved>(wrong)).Ok);
    }
}
