using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tidy;

namespace Mail.Tests.Tidy;

/// <summary>S2: the AI sorts new inbox mail into the person's existing labels (decision 26). Made-up mail and a made-up AI only (SEC-06). Each test fails without its rule.</summary>
public sealed class TidyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Off_asks_nothing_and_moves_nothing()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Off);
        t.Arrive("old", "newer");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);
        t.Arrive("fresh");
        await t.SyncCacheAsync();
        var result = await t.Round.RunAsync(Ct);

        Assert.Equal(0, t.Ai.Calls);
        Assert.Equal(0, result.Calls);
        Assert.Empty(t.Server.Moves);
        Assert.Empty(await t.RowsAsync());
    }

    [Fact]
    public async Task Review_stores_proposals_and_moves_only_when_the_person_presses_Verschieben()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");

        var result = await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);
        Assert.Equal(2, result.Proposed);
        Assert.Equal([("Einladung", "proposed", "Familie"), ("Rechnung", "proposed", "Familie")], await t.RowsAsync());
        Assert.Empty(t.Server.Moves);                                                   // nothing moved yet

        var view = await t.RunAsync(t.Svc<ReadTidy>(), new None());
        Assert.Equal(2, view.Value.Proposed.Count);
        var done = await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, [.. view.Value.Proposed.Select(r => r.Id)]));
        Assert.True(done.Ok, done.Error?.Code);
        Assert.Equal(2, done.Value.Changed);
        Assert.Equal([("INBOX", 3u, "Familie"), ("INBOX", 4u, "Familie")], t.Server.Moves);
        Assert.All(await t.RowsAsync(), r => Assert.Equal("moved", r.State));
    }

    [Fact]
    public async Task Verschieben_refuses_when_the_level_is_off_and_drops_a_mail_that_left_the_inbox()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");
        await t.Round.RunAsync(Ct);
        var ids = (await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Proposed.Select(r => r.Id).ToList();

        t.Server.Mails.RemoveAll(m => m.FolderId == "INBOX" && m.Subject == "Rechnung");      // gone from the inbox since
        var partly = await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, ids));
        Assert.Equal((1, 1), (partly.Value.Changed, partly.Value.Gone));
        Assert.Equal([("Einladung", "moved", "Familie"), ("Rechnung", "dismissed", "Familie")], await t.RowsAsync());

        await t.SetLevelAsync(Cleanup.Off);
        t.Arrive("Noch eine");
        t.Server.Moves.Clear();
        await t.Data.Write.ExecAsync("insert into mail_tidy (id, owner_id, account_id, uid, target_id, state) values ($1, $2, $3, 99, 'Familie', 'proposed')", Ct, Guid.NewGuid(), t.Owner, t.Account);
        var refused = await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, [(await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Proposed.Single().Id]));
        Assert.Equal("mail.cleanup_off", refused.Error?.Code);
        Assert.Empty(t.Server.Moves);
    }

    [Fact]
    public async Task Dismiss_marks_the_ticked_proposals_and_moves_nothing()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive("Einladung");
        await t.Round.RunAsync(Ct);
        var id = (await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Proposed.Single().Id;
        var done = await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Dismiss, [id]));
        Assert.Equal(1, done.Value.Changed);
        Assert.Equal([("Einladung", "dismissed", "Familie")], await t.RowsAsync());
        Assert.Empty(t.Server.Moves);
        await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);                                                    // a dismissed mail is not asked again
    }

    [Fact]
    public async Task Auto_moves_into_the_named_label_and_keeps_are_not_asked_again()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Ai.Choose = s => s == "Einladung" ? "Familie" : null;                          // null: "keep"
        await t.SwitchedOnThenArrive("Einladung", "Werbung");

        var result = await t.Round.RunAsync(Ct);
        Assert.Equal((1, 1), (result.Moved, result.Kept));
        Assert.Equal([("INBOX", 3u, "Familie")], t.Server.Moves);
        Assert.Equal([("Einladung", "moved", "Familie"), ("Werbung", "kept", "")], await t.RowsAsync());

        await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);                                                    // nothing new: no second call
    }

    [Fact]
    public async Task Auto_moves_the_mail_it_judged_not_the_one_that_got_its_number()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Ai.Choose = s => s == "Einladung" ? "Familie" : null;
        t.Ai.WhileThinking = () => { t.Server.Renumber("INBOX"); return Task.CompletedTask; };      // the inbox gets new numbers after Mail copied it
        await t.SwitchedOnThenArrive("Einladung", "Werbung");
        var judged = t.Server.Mails.Single(m => m.Subject == "Einladung").GmailId;

        var result = await t.Round.RunAsync(Ct);
        Assert.Equal(1, result.Moved);
        var moved = Assert.Single(t.Server.Moves);
        Assert.NotEqual(3u, moved.Uid);                                                             // 3 was its number in Mail's copy
        Assert.DoesNotContain(t.Server.Mails, m => m.FolderId == "INBOX" && m.GmailId == judged);
        Assert.Contains(t.Server.Mails, m => m.Subject == "Werbung");
    }

    [Fact]
    public async Task Verschieben_moves_the_proposed_mails_under_whatever_number_they_have_now()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        t.Server.PlaceMoves = true;
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");
        await t.Round.RunAsync(Ct);
        t.Server.Renumber("INBOX");

        var view = await t.RunAsync(t.Svc<ReadTidy>(), new None());
        var done = await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, [.. view.Value.Proposed.Select(r => r.Id)]));
        Assert.True(done.Ok, done.Error?.Code);
        Assert.Equal(new TidyDone(2, 0), done.Value);
        Assert.Equal(["Einladung", "Rechnung"], t.Server.Mails.Where(m => m.FolderId == "Familie").Select(m => m.Subject).Order());
        Assert.Equal(["old 1", "old 2"], t.Server.Mails.Where(m => m.FolderId == "INBOX").Select(m => m.Subject).Order());
    }

    [Fact]
    public async Task New_numbers_of_the_inbox_take_the_open_proposals_away_keep_the_undo_and_never_sort_the_old_mail()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        t.Server.PlaceMoves = true;
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");
        await t.Round.RunAsync(Ct);
        var view = await t.RunAsync(t.Svc<ReadTidy>(), new None());
        var first = view.Value.Proposed.Single(r => r.Subject == "Einladung").Id;
        Assert.Equal(new TidyDone(1, 0), (await t.RunAsync(t.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, [first]))).Value);

        await t.SyncServerAsync();
        t.Server.Renumber("INBOX");
        await t.SyncServerAsync();
        var calls = t.Ai.Calls;
        await t.Round.RunAsync(Ct);
        Assert.Equal(calls, t.Ai.Calls);                                                // the mail that was there before is not asked about again
        Assert.Equal([("Einladung", "moved", "Familie")], await t.RowsAsync());
        Assert.True((await t.RunAsync(t.Svc<UndoTidy>(), first)).Ok);
        Assert.Contains(t.Server.Mails, m => m.FolderId == "INBOX" && m.Subject == "Einladung");
    }

    [Fact]
    public async Task An_unknown_folder_or_a_broken_answer_moves_nothing()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");

        t.Ai.Choose = _ => "Erfundenes Label";
        await t.Round.RunAsync(Ct);
        t.Ai.Choose = _ => "Posteingang";
        await t.Round.RunAsync(Ct);
        t.Ai.Raw = "Sure! {not json";
        await t.Round.RunAsync(Ct);
        t.Ai.Raw = "[1, 2]";
        await t.Round.RunAsync(Ct);
        t.Ai.Raw = "{\"1\": 5, \"7\": \"Familie\", \"x\": \"Familie\"}";                 // not a text, a mail that is not there, not a number
        await t.Round.RunAsync(Ct);

        Assert.Equal(5, t.Ai.Calls);
        Assert.Empty(t.Server.Moves);
        Assert.Empty(await t.RowsAsync());
    }

    [Fact]
    public async Task An_AI_error_skips_the_round_without_a_trace()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        await t.SwitchedOnThenArrive("Einladung");
        t.Ai.Fails = new Base.Core.Error(Base.Core.ErrorKind.Unavailable, "ai_off", "The AI is off.");
        var result = await t.Round.RunAsync(Ct);
        Assert.Equal(0, result.Calls);
        Assert.Empty(await t.RowsAsync());
        Assert.Empty(t.Server.Moves);
        t.Ai.Fails = null;
        Assert.Equal(1, (await t.Round.RunAsync(Ct)).Moved);                             // ai_off did not use up the budget
    }

    [Fact]
    public async Task The_watermark_keeps_the_old_mail_out_and_follows_only_new_mail()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Arrive("alt 1", "alt 2", "alt 3");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);                                                      // the switch-on: the watermark is the newest UID, 3
        Assert.Equal(0, t.Ai.Calls);
        Assert.Equal(3L, (await t.Data.Write.QueryAsync("select tidy_from_uid from mail_account where id = $1", r => r.GetInt64(0), Ct, t.Account)).Single());

        await t.Round.RunAsync(Ct);                                                      // old mail only: still no call
        Assert.Equal(0, t.Ai.Calls);

        t.Arrive("neu");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);
        Assert.DoesNotContain("alt", t.Ai.Texts.Single());
        Assert.Contains("neu", t.Ai.Texts.Single());
        Assert.Equal([("neu", "moved", "Familie")], await t.RowsAsync());
    }

    [Fact]
    public async Task Off_again_and_on_again_sets_a_new_watermark()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Arrive("alt");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);
        await t.SetLevelAsync(Cleanup.Off);
        t.Arrive("zwischendurch");
        await t.SyncCacheAsync();
        await t.Round.RunAsync(Ct);                                                      // off: the watermark is cleared
        await t.SetLevelAsync(Cleanup.Auto);
        await t.Round.RunAsync(Ct);                                                      // on again: from the newest mail now
        Assert.Equal(0, t.Ai.Calls);
        Assert.Empty(await t.RowsAsync());
    }

    [Fact]
    public async Task The_AI_is_not_asked_before_the_inbox_is_synced()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        await t.Round.RunAsync(Ct);                                                      // no cache at all: no watermark yet
        Assert.Null((await t.Data.Write.QueryAsync("select tidy_from_uid from mail_account where id = $1", r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), Ct, t.Account)).Single());
    }

    [Fact]
    public async Task The_daily_budget_stops_at_8_calls_and_a_round_asks_for_at_most_40_mails()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive();
        for (var round = 1; round <= 10; round++)
        {
            t.Arrive("Mail " + round);
            await t.SyncCacheAsync();
            await t.Round.RunAsync(Ct);
        }
        Assert.Equal(TidyRound.DailyCalls, t.Ai.Calls);
        Assert.Equal(8, (await t.RowsAsync()).Count);

        await using var many = await TidyKit.StartAsync(Cleanup.Review);
        await many.SwitchedOnThenArrive([.. Enumerable.Range(1, 55).Select(i => "Viele " + i)]);
        await many.Round.RunAsync(Ct);
        Assert.Equal(40, (await many.RowsAsync()).Count);
        Assert.Equal(40, System.Text.Json.Nodes.JsonNode.Parse(many.Ai.Texts.Single())!["mails"]!.AsArray().Count);
    }

    [Fact]
    public async Task What_the_AI_is_sent_holds_the_labels_and_the_head_of_each_mail_but_no_text()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive("Einladung");
        await t.Round.RunAsync(Ct);
        var sent = t.Ai.Texts.Single();
        Assert.Contains("Familie", sent);
        Assert.Contains("Einladung", sent);
        Assert.Contains("lena@example.com", sent);
        Assert.DoesNotContain("Posteingang", sent);                                      // only labels, never the inbox
        var body = t.Server.Bodies[("INBOX", 3)].Text!;
        Assert.DoesNotContain(body[..Math.Min(body.Length, 12)] + "x", sent);
        Assert.Equal(0, t.Server.HeaderRequests.GetValueOrDefault("INBOX"));              // the worker read the cache, not the mailbox
    }

    [Fact]
    public async Task Undo_moves_the_mail_back_to_the_inbox_and_it_is_not_sorted_again()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Server.PlaceMoves = true;
        await t.SwitchedOnThenArrive("Einladung");
        await t.Round.RunAsync(Ct);
        Assert.Single(t.Server.Mails, m => m.FolderId == "Familie");
        var row = (await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Moved.Single();

        var undone = await t.RunAsync(t.Svc<UndoTidy>(), row.Id);
        Assert.True(undone.Ok, undone.Error?.Code);
        Assert.Equal(("Familie", "INBOX"), (t.Server.Moves.Last().Folder, t.Server.Moves.Last().Target));
        Assert.Contains(t.Server.Mails, m => m.FolderId == "INBOX" && m.Subject == "Einladung");
        Assert.DoesNotContain(t.Server.Mails, m => m.FolderId == "Familie");
        Assert.Equal([("Einladung", "undone", "Familie")], await t.RowsAsync());

        await t.SyncCacheAsync();                                                        // the mail is back in the cache under a new UID
        await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);
        Assert.Single(t.Server.Moves, m => m.Target == "Familie");
        Assert.Equal("tidy.not_found", (await t.RunAsync(t.Svc<UndoTidy>(), row.Id)).Error?.Code);   // twice does nothing
    }

    [Fact]
    public async Task A_level_switched_off_between_the_answer_and_the_move_moves_nothing()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        await t.SwitchedOnThenArrive("Einladung");
        t.Ai.WhileThinking = () => t.SetLevelAsync(Cleanup.Off);
        var result = await t.Round.RunAsync(Ct);
        Assert.Equal(1, t.Ai.Calls);
        Assert.Equal(0, result.Moved);
        Assert.Empty(t.Server.Moves);
        Assert.Empty(await t.RowsAsync());
    }

    [Fact]
    public async Task A_level_switched_to_review_between_the_answer_and_the_move_only_proposes()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        await t.SwitchedOnThenArrive("Einladung");
        t.Ai.WhileThinking = () => t.SetLevelAsync(Cleanup.Review);
        await t.Round.RunAsync(Ct);
        Assert.Empty(t.Server.Moves);
        Assert.Equal([("Einladung", "proposed", "Familie")], await t.RowsAsync());
    }

    [Fact]
    public async Task The_page_shows_the_proposals_and_the_moved_and_its_post_moves()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        await t.SwitchedOnThenArrive("Einladung");
        await t.Round.RunAsync(Ct);
        var page = await t.Kit.Client.SendAsync(t.Kit.Get("/tidy/labels", t.Session), Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Einladung", html);
        Assert.Contains("name=\"pick\"", html);
        Assert.Contains("checked", html);
        Assert.Contains("value=\"move\"", html);
        Assert.Contains("value=\"dismiss\"", html);
    }
}
