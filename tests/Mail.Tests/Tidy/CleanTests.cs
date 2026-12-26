using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Tidy;

namespace Mail.Tests.Tidy;

/// <summary>"Aufräumen" (DECISIONS 65): the run moves what the person left ticked, checks every guard again, goes on after a stop or a restart, and is taken back as a whole.</summary>
public sealed class CleanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Shop = "Shop <news@example.com>";

    private static async Task<GroupKit> LookedAsync(Func<GroupKit, Task> fill)
    {
        var k = await GroupKit.StartAsync();
        await fill(k);
        await k.LookAsync();
        return k;
    }

    [Fact]
    public async Task A_run_moves_what_is_left_ticked_and_remembers_what_was_unticked()
    {
        string one = "", two = "", other = "", code = "", labelled = "";
        await using var k = await LookedAsync(async k =>
        {
            one = await k.AddAsync(Shop, "News 1", unsubscribable: true);
            two = await k.AddAsync(Shop, "News 2", unsubscribable: true);
            other = await k.AddAsync("Other <o@example.com>", "Letter", unsubscribable: true);
            code = await k.AddAsync("Bank <b@example.com>", "Your login code");
            labelled = await k.AddAsync(Shop, "News 3", unsubscribable: true);
            await k.AddAsync(Shop, "News 3", folder: GroupKit.Label, same: labelled);
        });

        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters, SkipSenders: ["o@example.com"], SkipMails: [new MailPick(k.Account, two)]), new CleanChoice(Groups.Codes));

        Assert.Equal((RunState.Done, 3, 3, 0, 0, 0), (run.State, run.Total, run.Moved, run.Waiting, run.Kept, run.Failed));
        Assert.True(run.CanUndo);
        Assert.Equal([(Groups.Codes, 1, 1), (Groups.Newsletters, 2, 2)], run.Groups.Select(g => (g.Group, g.Total, g.Moved)));
        Assert.Equal([GroupKit.All], k.Where(one));
        Assert.Equal([GroupKit.Label], k.Where(labelled));          // out of the inbox, its label stays
        Assert.Equal([GroupKit.Trash], k.Where(code));
        Assert.Equal([GroupKit.Inbox], k.Where(two));
        Assert.Equal([GroupKit.Inbox], k.Where(other));
        Assert.Empty(k.Server.Deleted);
        Assert.Empty(await k.ProposedAsync());          // the moved ones are tidy, the unticked ones are a "no"
        Assert.Equal(2, await k.Data.Write.ScalarAsync<long>("select count(*) from mail_sort_no where owner_id = $1", Ct, k.Owner));
    }

    [Fact]
    public async Task Named_senders_and_mails_alone_are_taken()
    {
        string a = "", b = "", c = "";
        await using var k = await LookedAsync(async k =>
        {
            a = await k.AddAsync("A <a@example.com>", "News", unsubscribable: true);
            b = await k.AddAsync("B <b@example.com>", "News", unsubscribable: true);
            c = await k.AddAsync("C <c@example.com>", "News", unsubscribable: true);
        });

        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters, Senders: ["A@example.com"], Mails: [new MailPick(k.Account, c)]));

        Assert.Equal(2, run.Moved);
        Assert.Equal([GroupKit.All], k.Where(a));
        Assert.Equal([GroupKit.Inbox], k.Where(b));
        Assert.Equal([GroupKit.All], k.Where(c));
        Assert.Equal("tidy.run_empty", (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Offers)]))).Error!.Code);
        Assert.False((await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([]))).Ok);
    }

    [Fact]
    public async Task A_guard_that_becomes_true_between_the_look_and_the_move_keeps_the_mail()
    {
        string starredHere = "", starredThere = "", answered = "", written = "", free = "";
        await using var k = await LookedAsync(async k =>
        {
            starredHere = await k.AddAsync("A <a@example.com>", "News", unsubscribable: true);
            starredThere = await k.AddAsync("B <b@example.com>", "News", unsubscribable: true);
            written = await k.AddAsync("C <c@example.com>", "News", unsubscribable: true);
            answered = await k.AddAsync("D <d@example.com>", "A code is your login code", thread: "talk");
            free = await k.AddAsync("E <e@example.com>", "News", unsubscribable: true);
        });
        var started = (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters), new CleanChoice(Groups.Codes)]))).Value;
        Assert.Equal(5, started.Total);

        await k.Data.Write.ExecAsync("update mail_header set starred = true where owner_id = $1 and gmail_id = $2", Ct, k.Owner, starredHere);
        var i = k.Server.Mails.FindIndex(m => m.GmailId == starredThere);
        k.Server.Mails[i] = k.Server.Mails[i] with { Starred = true };          // starred a moment ago, the copy does not know it yet
        await k.AddAsync("me@example.com", "hello", folder: GroupKit.Sent, to: "c@example.com");
        await k.AddAsync("me@example.com", "Re: code", folder: GroupKit.Sent, to: "x@example.com", thread: "talk");
        await k.WorkAsync();

        var run = await k.RunViewAsync(started.Id);
        Assert.Equal((RunState.Done, 1, 4), (run.State, run.Moved, run.Kept));
        foreach (var id in new[] { starredHere, starredThere, written, answered }) Assert.Equal([GroupKit.Inbox], k.Where(id));
        Assert.Equal([GroupKit.All], k.Where(free));
    }

    [Fact]
    public async Task A_run_stops_between_batches_and_a_cut_off_run_goes_on_without_moving_twice()
    {
        await using var k = await GroupKit.StartAsync();
        await k.AddManyAsync(2 * CleanRound.Batch + 50, 5);
        await k.LookAsync();
        var started = (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters)]))).Value;
        Assert.Equal("tidy.run_busy", (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters)]))).Error!.Code);
        k.Server.BeforeMove = async () => await k.CallAsync<StopTidyRun, Guid, None>(started.Id);
        await k.WorkAsync();

        var stopped = await k.RunViewAsync(started.Id);
        Assert.Equal((RunState.Stopped, CleanRound.Batch, CleanRound.Batch + 50), (stopped.State, stopped.Moved, stopped.Waiting));

        // a new run takes what is left; the server stops in its second batch and the queue runs it again
        using var stop = new CancellationTokenSource();
        var moves = 0;
        k.Server.BeforeMove = () =>
        {
            if (++moves != 2) return Task.CompletedTask;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        var again = (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters)]))).Value;
        Assert.Equal(CleanRound.Batch + 50, again.Total);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => k.Jobs.RunOnceAsync(stop.Token));
        k.Server.BeforeMove = null;
        await k.WorkAsync();

        var done = await k.RunViewAsync(again.Id);
        Assert.Equal((RunState.Done, CleanRound.Batch + 50, 0), (done.State, done.Moved, done.Waiting));
        Assert.Equal(k.Server.Moves.Count, k.Server.Moves.Distinct().Count());
        Assert.Equal(2 * CleanRound.Batch + 50, k.Server.Moves.Count);
    }

    [Fact]
    public async Task A_move_whose_answer_was_lost_counts_as_the_runs_own()
    {
        var one = "";
        await using var k = await LookedAsync(async k => one = await k.AddAsync(Shop, "News", unsubscribable: true));
        k.Server.LoseAnswers = true;
        var started = (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters)]))).Value;
        await k.WorkAsync();
        k.Server.LoseAnswers = false;
        await k.Data.Write.ExecAsync("update jobs set run_after = now() where state = 'waiting'", Ct);          // the queue's pause is over
        await k.WorkAsync();
        var run = await k.RunViewAsync(started.Id);
        Assert.Equal((RunState.Done, 1, 0), (run.State, run.Moved, run.Gone));
        Assert.Equal([GroupKit.All], k.Where(one));
    }

    [Fact]
    public async Task The_whole_run_is_taken_back_with_its_labels_and_says_what_could_not_be()
    {
        string news = "", offer = "", lost = "";
        await using var k = await LookedAsync(async k =>
        {
            news = await k.AddAsync(Shop, "News", unsubscribable: true);
            offer = await k.AddAsync("Bank <b@example.com>", "Your login code");
            await k.AddAsync("Bank <b@example.com>", "Your login code", folder: GroupKit.Label, same: offer);
            lost = await k.AddAsync("Bank <b@example.com>", "Your security code");
        });
        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters), new CleanChoice(Groups.Codes));
        Assert.Equal(3, run.Moved);
        k.Server.Mails.RemoveAll(m => m.GmailId == lost);

        var started = await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Id);
        Assert.Equal(RunState.Running, started.Value.Undo);
        Assert.Equal("tidy.run_not_found", (await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Id)).Error!.Code);
        await k.WorkAsync();

        var back = await k.RunViewAsync(run.Id);
        Assert.Equal((RunState.Done, 2, 1, 0, false), (back.Undo, back.Restored, back.Lost, back.Moved, back.CanUndo));
        Assert.Equal([GroupKit.Inbox], k.Where(news));
        Assert.Equal([GroupKit.Label, GroupKit.Inbox], k.Where(offer));
    }

    [Fact]
    public async Task The_folder_for_paid_bills_is_made_and_a_group_whose_folder_cannot_be_made_says_why()
    {
        var bill = "";
        var news = "";
        await using var k = await LookedAsync(async k =>
        {
            k.Ai.Choose = s => s.StartsWith("Ihre Abrechnung", StringComparison.Ordinal) ? Groups.Bills : "";
            bill = await k.AddAsync("Power <p@example.com>", "Ihre Abrechnung", "Abgebucht am 3. Dezember.");
            news = await k.AddAsync(Shop, "News", unsubscribable: true);
        });

        k.Server.RefuseCreate = true;
        var refused = await k.TidyAsync(new CleanChoice(Groups.Bills), new CleanChoice(Groups.Newsletters));
        Assert.Equal((RunState.Done, 1, 1), (refused.State, refused.Moved, refused.Failed));
        Assert.Equal("tidy.no_folder", refused.Groups.Single(g => g.Group == Groups.Bills).Reason);
        Assert.Equal([GroupKit.Inbox], k.Where(bill));

        k.Server.RefuseCreate = false;
        var run = await k.TidyAsync(new CleanChoice(Groups.Bills));
        Assert.Equal(1, run.Moved);
        Assert.Contains(k.Server.Folders, f => f.Name == "Rechnungen");
        Assert.Equal(["Rechnungen"], k.Where(bill));
    }

    [Fact]
    public async Task A_run_over_three_groups_with_a_refused_mail_is_taken_back_exactly_and_deletes_nothing()
    {
        string news = "", code = "", refused = "", offer = "", kept = "";
        await using var k = await LookedAsync(async k =>
        {
            k.Ai.Choose = s => s.StartsWith("Angebot", StringComparison.Ordinal) ? Groups.Offers : "";
            news = await k.AddAsync(Shop, "News", unsubscribable: true);
            code = await k.AddAsync("Bank <b@example.com>", "Your login code");
            refused = await k.AddAsync("Bank <b@example.com>", "Your security code");
            offer = await k.AddAsync("Laden <l@example.com>", "Angebot der Woche");
            kept = await k.AddAsync("Frei <f@example.com>", "starred", starred: true, unsubscribable: true);
        });
        k.Server.RefusedMails.Add(refused);

        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters), new CleanChoice(Groups.Codes), new CleanChoice(Groups.Offers));

        Assert.Equal((RunState.Done, 4, 3, 0, 1), (run.State, run.Total, run.Moved, run.Waiting, run.Failed));
        Assert.Equal([GroupKit.All], k.Where(news));
        Assert.Equal([GroupKit.Trash], k.Where(code));
        Assert.Equal([GroupKit.Trash], k.Where(offer));
        Assert.Equal([GroupKit.Inbox], k.Where(refused));
        Assert.True(run.CanUndo);

        k.Server.Moves.Clear();
        Assert.True((await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Id)).Ok);
        await k.WorkAsync();

        var back = await k.RunViewAsync(run.Id);
        Assert.Equal((RunState.Done, 3, 0), (back.Undo, back.Restored, back.Lost));
        Assert.Equal(3, k.Server.Moves.Count);
        foreach (var id in new[] { news, code, offer, refused, kept }) Assert.Equal([GroupKit.Inbox], k.Where(id));
        Assert.Empty(k.Server.Deleted);          // nothing ever reaches DeleteAsync
    }

    [Fact]
    public async Task A_run_belongs_to_one_person()
    {
        await using var k = await LookedAsync(async k => await k.AddAsync(Shop, "News", unsubscribable: true));
        var (_, session) = await k.Kit.AddPersonAsync("Ben Test", "member");
        Assert.Equal("tidy.run_empty", (await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters)]), session)).Error!.Code);
        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters));
        Assert.Equal("tidy.run_not_found", (await k.CallAsync<ReadTidyRun, RunQuery, RunView>(new RunQuery(run.Id), session)).Error!.Code);
        Assert.Equal("tidy.run_not_found", (await k.CallAsync<ReadTidyRun, RunQuery, RunView>(new RunQuery(), session)).Error!.Code);
        Assert.Equal("tidy.run_not_found", (await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Id, session)).Error!.Code);
        Assert.Empty((await k.CallAsync<ReadTidyRuns, None, RunsView>(new None(), session)).Value.Runs);
        Assert.Single((await k.CallAsync<ReadTidyRuns, None, RunsView>(new None())).Value.Runs);
    }

    [Fact]
    public async Task Five_thousand_mails_go_in_one_run()
    {
        await using var k = await GroupKit.StartAsync();
        await k.AddManyAsync(5000, 50);
        await k.LookAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters));
        TestContext.Current.TestOutputHelper!.WriteLine($"run of 5,000 mails (fake mailbox): {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal((RunState.Done, 5000, 5000), (run.State, run.Total, run.Moved));
        Assert.Equal(5000, k.Server.Moves.Count);
        await k.CallAsync<UndoCleanRun, Guid, RunView>(run.Id);
        await k.WorkAsync();
        TestContext.Current.TestOutputHelper!.WriteLine($"run and back: {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(5000, (await k.RunViewAsync(run.Id)).Restored);
    }
}
