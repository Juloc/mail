using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Tests.Fakes;
using Mail.Tests.Tidy;
using Mail.Tidy;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using static Mail.Tests.OrganizeTests;

namespace Mail.Tests;

/// <summary>
/// The one safe way (DECISIONS 36): the clean-up, its Undo and the move proposals name a mail by its Gmail id, in a folder with new numbers and under any amount of newer mail; half a success is told as one and a second try changes nothing twice;
/// a server without mail ids is refused.
/// </summary>
public class ByMailIdTests
{
    private const string Inbox = OrganizeTests.Inbox, Label = OrganizeTests.Label, Projects = "Projekte";
    private const int Newer = 201;          // more than the 200 an Undo once looked through

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Pile(FakeMailServer server, string folder)
    {
        for (var i = 0; i < Newer; i++) server.Add(folder, "newer@example.com", "Newer " + i, "Text.");
    }

    private static MailHeader Of(FakeMailServer server, string subject) => server.Mails.Single(m => m.Subject == subject);

    private static List<(string Subject, string Folder)> Where(FakeMailServer server, params string[] subjects) => [.. subjects.Select(s => (s, Of(server, s).FolderId))];

    // ---- the automatic clean-up, "Verschieben" and apply_tidy, "Rückgängig" ----

    [Fact]
    public async Task The_clean_up_moves_the_judged_mail_of_a_renumbered_inbox_into_a_label_full_of_newer_mail()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Server.PlaceMoves = true;
        t.Ai.Choose = s => s == "Einladung" ? Label : null;
        t.Ai.WhileThinking = () => { t.Server.Renumber(Inbox); return Task.CompletedTask; };
        await t.SwitchedOnThenArrive("Einladung", "Werbung");
        Pile(t.Server, Label);

        Assert.Equal(1, (await t.Round.RunAsync(Ct)).Moved);
        Assert.Equal([("Einladung", Label), ("Werbung", Inbox), ("old 1", Inbox), ("old 2", Inbox)], Where(t.Server, "Einladung", "Werbung", "old 1", "old 2"));
    }

    [Fact]
    public async Task Apply_tidy_moves_the_proposed_mail_of_a_renumbered_inbox_and_its_Undo_finds_it_under_more_than_200_newer_in_a_renumbered_label()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        t.Server.PlaceMoves = true;
        t.Server.Add(Label, "oma@example.com", "Already there", "Text.");
        await t.SwitchedOnThenArrive("Einladung", "Rechnung");
        await t.Round.RunAsync(Ct);
        var id = (await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Proposed.Single(r => r.Subject == "Einladung").Id;
        t.Server.Renumber(Inbox);

        Assert.Equal(new TidyDone(1, 0), (await t.RunAsync(t.Svc<ApplyTidy>(), new TidyDecision(id))).Value);
        Assert.Equal([("Einladung", Label), ("Rechnung", Inbox)], Where(t.Server, "Einladung", "Rechnung"));

        t.Server.Renumber(Label);
        Pile(t.Server, Label);
        var back = await t.RunAsync(t.Svc<UndoTidy>(), id);
        Assert.True(back.Ok, back.Error?.Code);
        Assert.Equal((1, 1), (back.Value.Count, back.Value.Total));
        Assert.Equal([("Einladung", Inbox), ("Already there", Label)], Where(t.Server, "Einladung", "Already there"));
    }

    [Fact]
    public async Task A_second_apply_tidy_and_a_second_undo_tidy_after_a_lost_answer_move_nothing_twice_and_say_so()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        t.Server.PlaceMoves = true;
        await t.SwitchedOnThenArrive("Einladung");
        await t.Round.RunAsync(Ct);
        var id = (await t.RunAsync(t.Svc<ReadTidy>(), new None())).Value.Proposed.Single().Id;
        Pile(t.Server, Label);

        t.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await t.RunAsync(t.Svc<ApplyTidy>(), new TidyDecision(id))).Error!.Code);
        t.Server.LoseAnswers = false;
        var again = await t.RunAsync(t.Svc<ApplyTidy>(), new TidyDecision(id));
        Assert.Equal((0, 1), (again.Value.Changed, again.Value.Already));
        Assert.Contains("nothing was moved twice", again.Value.Result);
        Assert.Single(t.Server.Moves);
        Assert.Equal([("Einladung", "moved", Label)], await t.RowsAsync());

        t.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await t.RunAsync(t.Svc<UndoTidy>(), id)).Error!.Code);
        t.Server.LoseAnswers = false;
        var back = await t.RunAsync(t.Svc<UndoTidy>(), id);
        Assert.Contains("nothing was moved twice", back.Value.Result);
        Assert.Equal(2, t.Server.Moves.Count);
        Assert.Equal([("Einladung", "undone", Label)], await t.RowsAsync());
    }

    [Fact]
    public async Task The_tidy_page_tells_half_a_success_as_one_and_the_second_try_moves_the_rest()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        h.Server.Folders.Add(new MailFolder(Projects, Projects, "label", 0));
        var a = h.Server.Add(Inbox, "oma@example.com", "Einladung", "Text.");
        var b = h.Server.Add(Inbox, "oma@example.com", "Vertrag", "Text.");
        var first = await ProposedAsync(h, mia, a, Label);
        var second = await ProposedAsync(h, mia, b, Projects);
        h.Server.FailingTargets.Add(Projects);

        var post = new List<KeyValuePair<string, string>> { new("act", "move"), new("pick", first.ToString("D")), new("pick", second.ToString("D")) };
        var answer = await PostFieldsAsync(h, mia, "/tidy", post);
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, answer.StatusCode);
        Assert.Contains("tidy.did_moved_partly", Uri.UnescapeDataString(string.Join('\n', answer.Headers.GetValues("Set-Cookie"))));
        Assert.Equal(["moved", "proposed"], [await TidyStateAsync(h, first), await TidyStateAsync(h, second)]);
        Assert.Equal([("Einladung", Label), ("Vertrag", Inbox)], Where(h.Server, "Einladung", "Vertrag"));

        h.Server.FailingTargets.Clear();
        var rest = await h.RunAsync(mia, h.Svc<ApplyTidyPicks>(), new TidyPick(TidyPick.Move, [first, second]));
        Assert.Equal(new TidyDone(1, 0), rest.Value);          // the first is not open any more
        Assert.Equal([("Einladung", Label), ("Vertrag", Projects)], Where(h.Server, "Einladung", "Vertrag"));
        Assert.Equal(2, h.Server.Moves.Count);
    }

    private static async Task<Guid> ProposedAsync(ToolHarness h, Person who, MailHeader m, string target)
    {
        var id = Guid.NewGuid();
        await h.Data.Write.ExecAsync("insert into mail_tidy (id, owner_id, account_id, uid, gmail_id, target_id, from_text, subject, mail_date, state) values ($1, $2, $3, $4, $5, $6, 'oma@example.com', $7, now(), 'proposed')",
            Ct, id, who.Id, who.Account, (long)m.Uid, m.GmailId, target, m.Subject);
        return id;
    }

    private static async Task<string> TidyStateAsync(ToolHarness h, Guid id) =>
        (await h.Data.Write.QueryAsync("select state from mail_tidy where id = $1", r => r.GetString(0), Ct, id)).Single();

    // ---- move_proposal and undo_move_proposal ----

    private static async Task<(ToolHarness H, Person Mia)> ProposalsAsync()
    {
        var (h, mia) = await StartAsync();
        h.Server.PlaceMoves = true;
        h.Server.Folders.Add(new MailFolder(Projects, Projects, "label", 0));
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, $3, $3, 'label')", Ct, mia.Id, mia.Account, Projects);
        return (h, mia);
    }

    private static async Task<Proposal> ProposeAsync(ToolHarness h, Person who, params MailHeader[] mails)
    {
        var made = await h.RunAsync(who, h.Svc<ProposeMove>(), new NewMove([.. mails.Select(m => new MailRef(m.FolderId, m.Uid))], Projects));
        Assert.True(made.Ok, made.Error?.Code);
        return made.Value;
    }

    private static Task<Result<MoveDone>> MoveAsync(ToolHarness h, Person who, Proposal p) => h.RunAsync(who, h.Svc<MoveProposal>(), new ProposalRun(p.Id, p.Hash));

    [Fact]
    public async Task A_move_proposal_and_its_Undo_find_the_mails_of_renumbered_folders_under_more_than_200_newer()
    {
        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        var a = h.Server.Add(Inbox, "a@example.com", "A", "Text.");
        h.Server.Add(Inbox, "b@example.com", "Stays", "Text.");
        h.Server.Add(Projects, "c@example.com", "Already there", "Text.");
        var made = await ProposeAsync(h, mia, a);
        h.Server.Renumber(Inbox);
        Pile(h.Server, Projects);

        var done = await MoveAsync(h, mia, made);
        Assert.Equal(new MoveDone(1, 0, 0), done.Value);
        Assert.Equal([("A", Projects), ("Stays", Inbox)], Where(h.Server, "A", "Stays"));

        h.Server.Renumber(Projects);
        Pile(h.Server, Projects);
        var back = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.Equal((1, 1), (back.Value.Count, back.Value.Total));
        Assert.Equal([("A", Inbox), ("Stays", Inbox), ("Already there", Projects)], Where(h.Server, "A", "Stays", "Already there"));
    }

    [Fact]
    public async Task A_move_proposal_that_fails_in_a_later_folder_says_so_keeps_the_rest_open_and_is_taken_back_and_finished()
    {
        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        var a = h.Server.Add(Label, "a@example.com", "First", "Text.");          // "Familie" is moved before "INBOX"
        var b = h.Server.Add(Inbox, "b@example.com", "Second", "Text.");
        var made = await ProposeAsync(h, mia, a, b);
        h.Server.FailingWrites.Add(Inbox);

        var half = await MoveAsync(h, mia, made);
        Assert.True(half.Ok, half.Error?.Code);
        Assert.Equal(new MoveDone(1, 0, 1), half.Value);
        Assert.Contains("1 failed", half.Value.Result);
        Assert.Equal("open", await h.StateAsync(made.Id));
        Assert.Equal([("First", Projects), ("Second", Inbox)], Where(h.Server, "First", "Second"));
        var card = await h.RunAsync(mia, h.Svc<PreviewMoveProposal>(), new ProposalRun(made.Id, made.Hash));
        Assert.Equal("Second", Assert.Single(card.Value.Mails).Subject);          // only what is still to move

        // a second try that fails again changes nothing and is an error
        Assert.Equal("mail.server_failed", (await MoveAsync(h, mia, made)).Error!.Code);
        h.Server.FailingWrites.Clear();
        var rest = await MoveAsync(h, mia, made);
        Assert.Equal(new MoveDone(1, 0, 0), rest.Value);
        Assert.Equal("done", await h.StateAsync(made.Id));
        Assert.Equal(2, h.Server.Moves.Count);

        // the Undo takes back what both runs moved
        var back = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.Equal((2, 2), (back.Value.Count, back.Value.Total));
        Assert.Equal([("First", Label), ("Second", Inbox)], Where(h.Server, "First", "Second"));
    }

    [Fact]
    public async Task A_second_move_proposal_after_a_lost_answer_moves_nothing_twice_and_says_so()
    {
        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        var a = h.Server.Add(Inbox, "a@example.com", "Once", "Text.");
        var made = await ProposeAsync(h, mia, a);
        Pile(h.Server, Projects);
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await MoveAsync(h, mia, made)).Error!.Code);
        Assert.Equal("open", await h.StateAsync(made.Id));
        h.Server.LoseAnswers = false;
        var other = h.Server.Add(Inbox, "eve@example.com", "Another mail", "Text.");
        Assert.Equal(a.Uid, other.Uid);          // the number is another mail's now

        var again = await MoveAsync(h, mia, made);
        Assert.Equal(new MoveDone(0, 1, 0), again.Value);
        Assert.Contains("nothing was moved twice", again.Value.Result);
        Assert.Single(h.Server.Moves);
        Assert.Equal("done", await h.StateAsync(made.Id));
        Assert.Equal([("Another mail", Inbox), ("Once", Projects)], Where(h.Server, "Another mail", "Once"));
    }

    [Fact]
    public async Task An_undo_of_a_move_proposal_that_fails_halfway_says_so_keeps_the_rest_and_a_second_try_finishes_it()
    {
        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        var a = h.Server.Add(Label, "a@example.com", "First", "Text.");
        var b = h.Server.Add(Inbox, "b@example.com", "Second", "Text.");
        var made = await ProposeAsync(h, mia, a, b);
        Assert.True((await MoveAsync(h, mia, made)).Ok);
        h.Server.FailingTargets.Add(Inbox);

        var half = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.True(half.Ok, half.Error?.Code);
        Assert.Equal((1, 2), (half.Value.Count, half.Value.Total));
        Assert.Contains("1 failed", half.Value.Result);
        Assert.Equal([("First", Label), ("Second", Projects)], Where(h.Server, "First", "Second"));

        h.Server.FailingTargets.Clear();
        var rest = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.Equal((1, 1), (rest.Value.Count, rest.Value.Total));
        Assert.Equal([("First", Label), ("Second", Inbox)], Where(h.Server, "First", "Second"));
        Assert.Equal("proposal.nothing_to_undo", (await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Error!.Code);
        Assert.Equal(4, h.Server.Moves.Count);
    }

    [Fact]
    public async Task A_second_undo_of_a_move_proposal_after_a_lost_answer_says_the_mail_was_back()
    {
        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        var a = h.Server.Add(Inbox, "a@example.com", "Once", "Text.");
        var made = await ProposeAsync(h, mia, a);
        Assert.True((await MoveAsync(h, mia, made)).Ok);
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Error!.Code);
        h.Server.LoseAnswers = false;

        var back = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.Equal((1, 1), (back.Value.Count, back.Value.Total));
        Assert.Contains("nothing was moved twice", back.Value.Result);
        Assert.Equal(2, h.Server.Moves.Count);
    }

    // ---- a server without mail ids ----

    [Fact]
    public async Task A_server_without_mail_ids_refuses_the_clean_up_the_proposals_and_the_list_actions()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Server.NoIds = true;
        await t.SwitchedOnThenArrive("Einladung");
        Assert.Equal(0, (await t.Round.RunAsync(Ct)).Moved);
        Assert.Equal(0, t.Ai.Calls);
        var row = Guid.NewGuid();
        await t.Data.Write.ExecAsync("insert into mail_tidy (id, owner_id, account_id, uid, target_id, state) values ($1, $2, $3, 3, $4, 'proposed')", Ct, row, t.Owner, t.Account, Label);
        await t.SetLevelAsync(Cleanup.Review);
        Assert.Equal("organize.no_id", (await t.RunAsync(t.Svc<ApplyTidy>(), new TidyDecision(row))).Error!.Code);
        await t.Data.Write.ExecAsync("update mail_tidy set state = 'moved' where id = $1", Ct, row);
        Assert.Equal("organize.no_id", (await t.RunAsync(t.Svc<UndoTidy>(), row)).Error!.Code);
        Assert.Empty(t.Server.Moves);

        var (h, mia) = await ProposalsAsync();
        await using var _ = h;
        h.Server.NoIds = true;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "No id");
        var made = await ProposeAsync(h, mia, m);
        Assert.Equal("organize.no_id", (await MoveAsync(h, mia, made)).Error!.Code);
        Assert.Equal("organize.no_id", (await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.Uid], true))).Error!.Code);
        Assert.Equal("organize.no_id", (await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.Uid], Label))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Empty(h.Server.FlagChanges);
        Assert.Equal("open", await h.StateAsync(made.Id));
    }

    // ---- new numbers of a folder, and the rows of a list ----

    private static async Task SyncAsync(ToolHarness h, Person who)
    {
        await using var server = (await h.Fake.OpenAsync(who.Id, who.Account, Ct))!;
        await h.Kit.App.Services.GetRequiredService<Mail.Sync.SyncRound>().RunAsync(who.Id, who.Account, server, Ct);
    }

    private static async Task<(uint Uid, Guid Row)> RowAsync(ToolHarness h, Person who, string subject) =>
        (await h.Data.Write.QueryAsync("select uid, row_id from mail_header where owner_id = $1 and folder_id = 'INBOX' and subject = $2", r => ((uint)r.GetInt64(0), r.GetGuid(1)), Ct, who.Id, subject)).Single();

    [Fact]
    public async Task New_numbers_of_a_folder_drop_the_flag_Undo_keep_the_move_Undo_and_the_row_id_stays_the_mails()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        h.Server.Add(Inbox, "a@example.com", "A", "Text.");
        h.Server.Add(Inbox, "b@example.com", "B", "Text.");
        h.Server.Add(Inbox, "c@example.com", "C", "Text.");
        await SyncAsync(h, mia);
        var star = await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [(await RowAsync(h, mia, "A")).Uid], true));
        var move = await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [(await RowAsync(h, mia, "B")).Uid], Label));
        var before = await RowAsync(h, mia, "A");

        h.Server.Renumber(Inbox);
        await SyncAsync(h, mia);
        var after = await RowAsync(h, mia, "A");
        Assert.NotEqual(before.Uid, after.Uid);
        Assert.Equal(before.Row, after.Row);
        Assert.Equal("organize.undo_none", (await h.RunAsync(mia, h.Svc<UndoOrganize>(), star.Value.Id)).Error!.Code);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), move.Value.Id)).Ok);
        Assert.Equal([("B", Inbox)], Where(h.Server, "B"));
    }

    [Fact]
    public async Task A_search_row_that_is_in_Mails_copy_can_be_chosen_and_one_that_is_not_stays_as_it_was()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Plan cached");
        h.Server.Add(Inbox, "anna@example.com", "Plan not cached", "Text.");
        var row = (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1", r => r.GetGuid(0), Ct, mia.Id)).Single();

        var found = await h.RunAsync(mia, h.Svc<Mail.Inbox.ListMail>(), new Mail.Inbox.MailQuery("inbox", Search: "Plan"));
        Assert.Equal(row, found.Value.Items.Items.Single(r => r.Subject == "Plan cached").RowId);
        Assert.Equal(Guid.Empty, found.Value.Items.Items.Single(r => r.Subject == "Plan not cached").RowId);

        var post = new List<KeyValuePair<string, string>> { new("do", "archive"), new("next", "/?q=Plan"), new("m", row.ToString("D")) };
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, (await PostFieldsAsync(h, mia, "/mail/act", post)).StatusCode);
        Assert.Equal(OrganizeTests.All, Assert.Single(h.Server.Moves).Target);
        Assert.Equal("Plan not cached", Assert.Single(h.Server.Mails, x => x.FolderId == Inbox).Subject);          // the chosen one left, the other stays
    }
}
