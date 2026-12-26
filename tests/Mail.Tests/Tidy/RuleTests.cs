using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>"Ab jetzt immer" (DECISIONS 65): new inbox mail is moved by the rules, never a person's, and what a rule did is taken back like any run.</summary>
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

    private static Task HourlyAsync(GroupKit k) => k.Kit.App.Services.GetRequiredService<RuleRunner>().RunDueAsync(Ct);

    /// <summary>The rules were made 40 days ago, so mails of any age below that are "since the rule".</summary>
    private static Task RulesAreOldAsync(GroupKit k) => k.Data.Write.ExecAsync("update mail_rule set created = now() - interval '40 days', looked = now() - interval '40 days' where owner_id = $1", Ct, k.Owner);

    private static Task AgeAsync(GroupKit k, string id, double days) => k.Data.Write.ExecAsync("update mail_header set arrived = now() - make_interval(mins => $3) where owner_id = $1 and gmail_id = $2", Ct, k.Owner, id, (int)(days * 24 * 60));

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
        var free = await ArriveAsync(k, "Shop <shop@example.com>", "Plain notice");
        await ApplyAsync(k);

        foreach (var id in new[] { written, answered, starred, bill, refused }) Assert.Equal([GroupKit.Inbox], k.Where(id));
        Assert.Equal([GroupKit.All], k.Where(free));          // a young newsletter: rules move it as it arrives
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
    public async Task A_rule_whose_move_failed_is_tried_again_by_the_hourly_pass()
    {
        await using var k = await GroupKit.StartAsync();
        await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        var first = await ArriveAsync(k, Shop, "News");
        k.Server.FailWrites = true;
        await ApplyAsync(k);
        k.Server.FailWrites = false;
        Assert.Equal([GroupKit.Inbox], k.Where(first));
        await HourlyAsync(k);          // no new mail is needed
        Assert.Equal([GroupKit.All], k.Where(first));
    }

    [Fact]
    public async Task The_sync_runs_the_rules_as_soon_as_the_mail_is_in_the_copy()
    {
        await using var k = await GroupKit.StartAsync();
        await SaveAsync(k, new SaveRuleInput(Senders: ["news@example.com"]));
        await RulesAreOldAsync(k);
        await k.RegularAsync(Shop);
        var id = k.Server.Add(GroupKit.Inbox, Shop, "Fresh from the server", "made-up text", date: DateTimeOffset.UtcNow.AddMinutes(-1)).GmailId;
        k.Server.Unsubscribable.Add(id);

        await ActivatorUtilities.CreateInstance<Mail.Sync.SyncWorker>(k.Kit.App.Services).RunOnceAsync(Ct);

        Assert.Equal([GroupKit.All], k.Where(id));
    }

    [Theory]
    [InlineData(Groups.Newsletters, 0)]
    [InlineData(Groups.Networks, 0)]
    [InlineData(Groups.Reviews, 0)]
    [InlineData(Groups.Codes, 1)]
    [InlineData(Groups.Offers, 60)]
    [InlineData(Groups.Parcels, 14)]
    [InlineData(Groups.Bills, 14)]
    [InlineData(Groups.Appointments, 60)]
    [InlineData(null, 14)]
    public void The_groups_of_old_mail_wait(string? group, int days) => Assert.Equal(days, Groups.WaitDays(group));

    private static Task JudgeAsync(GroupKit k, string sender, string subject, string group) =>
        k.Data.Write.ExecAsync("insert into mail_sort (owner_id, account_id, sender, pattern, grp, judged_by, made) values ($1, $2, $3, $4, $5, 'ai', now())", Ct, k.Owner, k.Account, sender, SubjectPattern.Of(subject), group);

    [Fact]
    public async Task A_group_and_a_senders_rule_move_a_mail_when_it_is_old_enough_the_hourly_pass_does_it()
    {
        await using var k = await GroupKit.StartAsync();
        await JudgeAsync(k, "track@example.org", "Your parcel arrived", Groups.Parcels);
        await JudgeAsync(k, "track@example.org", "Your parcel is coming", Groups.Parcels);
        await SaveAsync(k, new SaveRuleInput(Groups.Parcels));
        await SaveAsync(k, new SaveRuleInput(Senders: ["login@example.net", "other@example.com"]));
        await RulesAreOldAsync(k);
        Assert.Equal([14, 14], (await RulesAsync(k)).Select(r => r.WaitDays));

        var parcel = await ArriveAsync(k, "Parcel <track@example.org>", "Your parcel arrived", unsubscribable: false);
        var code = await ArriveAsync(k, "Login <login@example.net>", "Your login code", unsubscribable: false);
        var unjudged = await ArriveAsync(k, "Other <other@example.com>", "A plain thing", unsubscribable: false);
        await ApplyAsync(k);
        Assert.Empty(k.Server.Moves);          // all of them young

        await AgeAsync(k, code, 1.5);
        await AgeAsync(k, parcel, 13);
        await AgeAsync(k, unjudged, 13);
        await HourlyAsync(k);
        Assert.Equal([GroupKit.All], k.Where(code));
        Assert.Equal([GroupKit.Inbox], k.Where(parcel));
        Assert.Equal([GroupKit.Inbox], k.Where(unjudged));

        var coming = await ArriveAsync(k, "Parcel <track@example.org>", "Your parcel is coming", unsubscribable: false);
        await AgeAsync(k, coming, 30);
        await AgeAsync(k, parcel, 15);
        await AgeAsync(k, unjudged, 15);
        await HourlyAsync(k);
        Assert.Equal([GroupKit.All], k.Where(parcel));
        Assert.Equal([GroupKit.All], k.Where(unjudged));
        Assert.Equal([GroupKit.Inbox], k.Where(coming));          // nothing says that it came: 60 days
    }

    [Fact]
    public async Task A_newsletter_by_the_header_that_speaks_of_more_waits_for_the_AI()
    {
        await using var k = await GroupKit.StartAsync();
        await SaveAsync(k, new SaveRuleInput(Groups.Newsletters));
        await SaveAsync(k, new SaveRuleInput(Senders: ["own@example.com"]));
        var parcel = await ArriveAsync(k, Shop, "Your parcel is on its way");
        var own = await ArriveAsync(k, "Own <own@example.com>", "Dein Termin am Montag");
        var plain = await ArriveAsync(k, Shop, "Weekly news");
        await ApplyAsync(k);

        Assert.Equal([GroupKit.All], k.Where(plain));
        Assert.Equal([GroupKit.Inbox], k.Where(parcel));
        Assert.Equal([GroupKit.Inbox], k.Where(own));

        // a look asks about mail older than 14 days; the AI says it is a newsletter, but the words of the mail speak of a parcel: the group's rule leaves it, the sender's own rule waited its 14 days
        await RulesAreOldAsync(k);
        foreach (var id in new[] { parcel, own })
        {
            await AgeAsync(k, id, 15);
            await k.Data.Write.ExecAsync("update mail_header set date = arrived where owner_id = $1 and gmail_id = $2", Ct, k.Owner, id);
        }
        k.Ai.Choose = _ => Groups.Newsletters;
        await k.LookAsync();
        await HourlyAsync(k);
        Assert.Equal([GroupKit.Inbox], k.Where(parcel));
        Assert.Equal([GroupKit.All], k.Where(own));
    }

    [Theory]
    [InlineData("Your order has shipped", true)]
    [InlineData("Deine Sendung ist unterwegs", true)]
    [InlineData("Auslieferung heute", true)]
    [InlineData("Terminbestätigung", true)]
    [InlineData("Your appointment tomorrow", true)]
    [InlineData("Ihre Rechnung", true)]
    [InlineData("Payment received", true)]
    [InlineData("Erstattung 12,50 €", true)]
    [InlineData("Weekly news", false)]
    [InlineData("Neu im Shop: Winterjacken", false)]
    [InlineData("A membership letter", false)]
    public void What_speaks_of_a_parcel_an_appointment_or_money(string subject, bool more) => Assert.Equal(more, SortRules.SpeaksOfMore(subject));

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
