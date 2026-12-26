using System.Text.Json.Nodes;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Mail.Tests.Fakes;
using Mail.Tests.Tidy;
using Mail.Tidy;
using Mail.Tools;
using FolderAttributes = MailKit.FolderAttributes;
using Microsoft.Extensions.DependencyInjection;
using static Mail.Tests.ToolHarness;

namespace Mail.Tests;

/// <summary>
/// Organizing mail never fails on a folder Mail's copy does not keep, never undoes the person's own step and never tells an untruth (DECISIONS 34 to 36). Every folder row of the cache is written by a real sync round; the mailbox is the fake one,
/// which behaves like Gmail. Made-up mail only (SEC-06).
/// </summary>
public class SafeStepsTests
{
    private const string Inbox = "INBOX", Trash = "[Gmail]/Trash", All = "[Gmail]/All Mail", Label = "Familie", Projects = "Projekte";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task SyncAsync(ToolHarness h, Person who)
    {
        await using var server = (await h.Fake.OpenAsync(who.Id, who.Account, Ct))!;
        await h.Kit.App.Services.GetRequiredService<SyncRound>().RunAsync(who.Id, who.Account, server, Ct);
    }

    /// <summary>A person whose copy of the mailbox is what one sync round wrote, with the mails named here in the inbox.</summary>
    private static async Task<(ToolHarness H, Person Mia)> StartAsync(params string[] subjects)
    {
        var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        h.Server.Folders.Add(new MailFolder(Projects, Projects, "label", 0));
        foreach (var s in subjects) h.Server.Add(Inbox, "anna@example.com", s, "made-up text of " + s);
        await SyncAsync(h, mia);
        return (h, mia);
    }

    private static MailHeader Of(FakeMailServer server, string subject) => server.Mails.First(m => m.Subject == subject);

    /// <summary>Where a mail is labelled now, as one text.</summary>
    private static string Where(FakeMailServer server, string subject) => string.Join(", ", server.Mails.Where(m => m.Subject == subject).Select(m => m.FolderId).Order(StringComparer.Ordinal));

    private static async Task<List<string>> CachedAsync(ToolHarness h, Guid owner, string folder) =>
        await h.Data.Write.QueryAsync("select subject from mail_header where owner_id = $1 and folder_id = $2 order by subject", r => r.GetString(0), Ct, owner, folder);

    private static async Task<string> RowAsync(ToolHarness h, Guid owner, string folder, string subject) =>
        (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and folder_id = $2 and subject = $3", r => r.GetGuid(0), Ct, owner, folder, subject)).Single().ToString("D");

    private static async Task<string> PostAsync(ToolHarness h, Person who, string act, IEnumerable<string> rows, string? target = null)
    {
        var fields = new List<KeyValuePair<string, string>> { new("do", act), new("next", "/") };
        fields.AddRange(rows.Select(r => new KeyValuePair<string, string>("m", r)));
        if (target is not null) fields.Add(new("target", target));
        var answer = await OrganizeTests.PostFieldsAsync(h, who, "/mail/act", fields);
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, answer.StatusCode);
        return Uri.UnescapeDataString(string.Join('\n', answer.Headers.GetValues("Set-Cookie")));
    }

    // ---- 1: All Mail ----

    [Fact]
    public async Task Archive_works_after_a_real_sync_and_All_Mail_is_a_list_nowhere()
    {
        var (h, mia) = await StartAsync("Plan", "Found");
        await using var _ = h;
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_sync where owner_id = $1 and role = 'all'", r => r.GetInt64(0), Ct, mia.Id)).Single());

        var done = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [Of(h.Server, "Plan").GmailId]));
        Assert.True(done.Ok, done.Error?.Code);
        Assert.Equal(All, Where(h.Server, "Plan"));
        Assert.DoesNotContain("Plan", await CachedAsync(h, mia.Id, Inbox));

        // a mail search_mail found in All Mail is archived from the inbox, and taken back into it
        var (_, found) = await h.CallAsync(mia, "search_mail", new { query = "Found" });
        var hit = P(found, "mails")!.AsArray().Single()!;
        Assert.Equal(All, P(hit, "folder")!.GetValue<string>());
        var archived = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, All, [P(hit, "id")!.GetValue<string>()]));
        Assert.True(archived.Ok, archived.Error?.Code);
        Assert.Equal(All, Where(h.Server, "Found"));
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), archived.Value.Id)).Ok);
        Assert.Equal(Inbox, Where(h.Server, "Found"));

        var (_, folders) = await h.CallAsync(mia, "list_folders");
        Assert.DoesNotContain(P(folders, "folders")!.AsArray(), f => P(f, "role")!.GetValue<string>() == "all");
    }

    // ---- 2: the clean-up never undoes the person's own step ----

    private static async Task<TidyKit> CleanUpAsync(Func<string, string?> choose, params string[] arriving)
    {
        var t = await TidyKit.StartAsync(Cleanup.Auto);
        t.Ai.Choose = choose;
        t.Arrive("Old");
        await t.SyncServerAsync();
        await t.Round.RunAsync(Ct);          // switched on: what is there now is never judged by its number
        t.Arrive(arriving);
        await t.SyncServerAsync();
        return t;
    }

    private static async Task RoundAsync(TidyKit t)
    {
        await t.SyncServerAsync();
        await t.Round.RunAsync(Ct);
    }

    [Fact]
    public async Task A_mail_the_person_puts_back_elsewhere_is_never_moved_again()
    {
        await using var t = await CleanUpAsync(s => s == "Moved" ? Label : null, "Moved", "Kept");
        await t.Round.RunAsync(Ct);
        Assert.Equal(Label, Where(t.Server, "Moved"));

        // the person, in Gmail itself: the moved one back into the inbox; the kept one out and back
        await t.Server.MoveAsync(Label, [Of(t.Server, "Moved").Uid], Inbox, Ct);
        await t.Server.MoveAsync(Inbox, [Of(t.Server, "Kept").Uid], Label, Ct);
        await RoundAsync(t);
        await t.Server.MoveAsync(Label, [Of(t.Server, "Kept").Uid], Inbox, Ct);
        t.Ai.Choose = _ => Label;
        await RoundAsync(t);

        Assert.Equal(1, t.Ai.Calls);
        Assert.Equal(Inbox, Where(t.Server, "Moved"));
        Assert.Equal(Inbox, Where(t.Server, "Kept"));
    }

    [Fact]
    public async Task A_kept_mail_is_not_judged_again_after_the_inbox_got_new_numbers()
    {
        await using var t = await CleanUpAsync(_ => null, "Kept");
        await t.Round.RunAsync(Ct);
        t.Server.Renumber(Inbox);
        await RoundAsync(t);          // the copy is read again and the mark set anew
        await t.Server.MoveAsync(Inbox, [Of(t.Server, "Kept").Uid], Label, Ct);
        await RoundAsync(t);
        await t.Server.MoveAsync(Label, [Of(t.Server, "Kept").Uid], Inbox, Ct);
        t.Ai.Choose = _ => Label;
        await RoundAsync(t);
        Assert.Equal(1, t.Ai.Calls);
        Assert.Equal(Inbox, Where(t.Server, "Kept"));
    }

    [Theory]
    [InlineData("undo_archive")]
    [InlineData("restore")]
    [InlineData("undo_trash")]
    [InlineData("move_to_inbox")]
    public async Task A_mail_the_app_brought_into_the_inbox_is_never_judged(string way)
    {
        // "Old" was there before the clean-up was switched on: it has never been judged and has no row
        await using var t = await CleanUpAsync(_ => Label);
        var id = Of(t.Server, "Old").GmailId;
        MailSelection From(string folder) => new(t.Account, folder, [id]);

        if (way == "undo_archive")
            Assert.True((await t.RunAsync(t.Svc<UndoOrganize>(), (await t.RunAsync(t.Svc<ArchiveMail>(), From(Inbox))).Value.Id)).Ok);
        else if (way == "move_to_inbox")
        {
            Assert.True((await t.RunAsync(t.Svc<MoveMail>(), new MoveSelection(t.Account, Inbox, [id], Label))).Ok);
            Assert.True((await t.RunAsync(t.Svc<MoveMail>(), new MoveSelection(t.Account, Label, [id], Inbox))).Ok);
        }
        else
        {
            var trashed = await t.RunAsync(t.Svc<TrashMail>(), From(Inbox));
            if (way == "restore") Assert.True((await t.RunAsync(t.Svc<RestoreMail>(), From(Trash))).Ok);
            else Assert.True((await t.RunAsync(t.Svc<UndoOrganize>(), trashed.Value.Id)).Ok);
        }
        Assert.Equal(Inbox, Where(t.Server, "Old"));
        await RoundAsync(t);

        Assert.Equal(0, t.Ai.Calls);
        Assert.Equal(Inbox, Where(t.Server, "Old"));
    }

    // ---- 3: tools name mails by lasting id ----

    private const string LongId = "1790000000000000001";          // a Gmail message id as it comes: the tool door must leave it

    [Fact]
    public async Task Every_read_tool_gives_the_id_and_the_tools_act_on_that_mail_whatever_its_number_is_by_then()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.Add(Inbox, "anna@example.com", "Chosen", "Text.", date: DateTimeOffset.UtcNow);
        h.Server.Mails[0] = h.Server.Mails[0] with { GmailId = LongId };
        h.Server.Bodies[(Inbox, 1)] = h.Server.Bodies[(Inbox, 1)] with { Header = h.Server.Mails[0] };
        h.Server.Add(Inbox, "bert@example.com", "Other", "Text.", date: DateTimeOffset.UtcNow);
        await SyncAsync(h, mia);

        var (_, list) = await h.CallAsync(mia, "list_mail", new { folder = Inbox });
        Assert.Equal(LongId, P(P(list, "mails")!.AsArray().Single(m => P(m, "subject")!.GetValue<string>() == "Chosen"), "id")!.GetValue<string>());
        var (_, mail) = await h.CallAsync(mia, "read_mail", new { folder = Inbox, uid = 1 });
        Assert.Equal(LongId, P(P(mail, "mail"), "id")!.GetValue<string>());
        var (_, thread) = await h.CallAsync(mia, "read_thread", new { thread = "t1" });
        Assert.Equal(LongId, P(P(thread, "mails")![0], "id")!.GetValue<string>());
        var (_, digest) = await h.CallAsync(mia, "digest");
        Assert.Contains(P(P(digest, "mailboxes")![0], "newest")!.AsArray(), m => P(m, "id")!.GetValue<string>() == LongId);

        // the folder gets new numbers and is read again: the number "Chosen" had names "Other" now
        h.Server.Renumber(Inbox);
        await SyncAsync(h, mia);
        var (_, card) = await h.CallAsync(mia, "trash_mail", new { account = mia.Account, folder = Inbox, ids = new[] { LongId } });
        Assert.EndsWith("| Chosen", P(P(card, "preview"), "mails")!.AsArray().Single()!.GetValue<string>());
        var star = await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [LongId], true));
        Assert.True(star.Ok, star.Error?.Code);
        Assert.True(Of(h.Server, "Chosen").Starred);
        Assert.False(Of(h.Server, "Other").Starred);

        // what search_mail found is in All Mail, which Mail's copy does not keep: the card and the action ask the mailbox
        var (_, found) = await h.CallAsync(mia, "search_mail", new { query = "Other" });
        var hit = P(found, "mails")!.AsArray().Single()!;
        var (folder, id) = (P(hit, "folder")!.GetValue<string>(), P(hit, "id")!.GetValue<string>());
        Assert.Equal(All, folder);
        var (_, asked) = await h.CallAsync(mia, "trash_mail", new { account = mia.Account, folder, ids = new[] { id } });
        Assert.EndsWith("| Other", P(P(asked, "preview"), "mails")!.AsArray().Single()!.GetValue<string>());
        var read = await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, folder, [id], true));
        Assert.True(read.Ok, read.Error?.Code);
        Assert.True(Of(h.Server, "Other").Seen);
        var proposal = await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey(folder, id)], Projects));
        var preview = await h.RunAsync(mia, h.Svc<PreviewMoveProposal>(), new ProposalRun(proposal.Value.Id, proposal.Value.Hash));
        Assert.Equal("Other", preview.Value.Mails.Single().Subject);
        Assert.Equal(new MoveDone(1, 0, 0), (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(proposal.Value.Id, proposal.Value.Hash))).Value);
        Assert.Equal($"{Inbox}, {Projects}", Where(h.Server, "Other"));          // a move out of All Mail only adds the label
        Assert.True((await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), proposal.Value.Id)).Ok);
        Assert.Equal(Inbox, Where(h.Server, "Other"));
        var trashed = await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, folder, [id]));
        Assert.True(trashed.Ok, trashed.Error?.Code);
        Assert.Equal(Trash, Where(h.Server, "Other"));
        Assert.DoesNotContain("Other", await CachedAsync(h, mia.Id, Inbox));
        Assert.Equal(Inbox, Where(h.Server, "Chosen"));
    }

    // ---- 4: a lost answer ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_try_finds_the_mail_in_its_target_and_offers_the_Undo(bool syncedInBetween)
    {
        var (h, mia) = await StartAsync("Once", "Stays");
        await using var _ = h;
        var choice = new MoveSelection(mia.Account, Inbox, [Of(h.Server, "Once").GmailId], Label);
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<MoveMail>(), choice)).Error!.Code);
        h.Server.LoseAnswers = false;
        if (syncedInBetween) await SyncAsync(h, mia);          // the copy has forgotten the mail in the inbox by then

        var again = await h.RunAsync(mia, h.Svc<MoveMail>(), choice);
        Assert.True(again.Ok, again.Error?.Code);
        Assert.Equal((1, 0, 0), (again.Value.Count, again.Value.Gone, again.Value.Already));
        Assert.Single(h.Server.Moves);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), again.Value.Id)).Ok);
        Assert.Equal(Inbox, Where(h.Server, "Once"));
    }

    [Fact]
    public async Task A_move_whose_record_could_not_be_written_is_found_by_the_next_try_with_its_labels()
    {
        var (h, mia) = await StartAsync("Once");
        await using var _ = h;
        h.Server.Label(Of(h.Server, "Once"), Label);
        var choice = new MailSelection(mia.Account, Inbox, [Of(h.Server, "Once").GmailId]);
        await h.Data.Write.ExecAsync("alter table mail_undo add constraint broken check (false) not valid", Ct);
        var broke = false;
        try { broke = !(await h.RunAsync(mia, h.Svc<TrashMail>(), choice)).Ok; }
        catch (Exception) { broke = true; }
        Assert.True(broke);
        Assert.Equal(Trash, Where(h.Server, "Once"));          // the server did it
        await h.Data.Write.ExecAsync("alter table mail_undo drop constraint broken", Ct);

        var again = await h.RunAsync(mia, h.Svc<TrashMail>(), choice);
        Assert.True(again.Ok, again.Error?.Code);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), again.Value.Id)).Ok);
        Assert.Equal($"{Label}, {Inbox}", Where(h.Server, "Once"));
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_move_try", r => r.GetInt64(0), Ct)).Single());
    }

    [Fact]
    public async Task The_clean_up_looks_in_the_label_after_a_failed_move_and_writes_it_down_with_its_Undo()
    {
        await using var t = await CleanUpAsync(_ => Label, "Lost");
        t.Server.LoseAnswers = true;
        Assert.Equal(1, (await t.Round.RunAsync(Ct)).Moved);
        t.Server.LoseAnswers = false;
        Assert.Contains(("Lost", "moved", Label), await t.RowsAsync());

        var row = (await t.RunAsync(t.Svc<ReadTidy>(), new Base.Service.None())).Value.Moved.Single();
        Assert.True((await t.RunAsync(t.Svc<UndoTidy>(), row.Id)).Ok);
        Assert.Equal(Inbox, Where(t.Server, "Lost"));
    }

    [Fact]
    public async Task The_clean_up_writes_down_nothing_when_a_failed_move_moved_nothing()
    {
        await using var t = await CleanUpAsync(_ => Label, "Refused");
        t.Server.FailingWrites.Add(Inbox);
        Assert.Equal(0, (await t.Round.RunAsync(Ct)).Moved);
        Assert.Empty(await t.RowsAsync());
        Assert.Equal(0, (await t.Data.Write.QueryAsync("select count(*) from mail_move_try", r => r.GetInt64(0), Ct)).Single());
    }

    // ---- 5: Gmail's labels ----

    [Fact]
    public async Task Undo_gives_back_the_labels_a_trash_or_a_move_took_and_the_person_is_told()
    {
        var (h, mia) = await StartAsync("Trashed", "Filed");
        await using var _ = h;
        h.Server.Label(Of(h.Server, "Trashed"), Label);
        h.Server.Label(Of(h.Server, "Trashed"), Projects);
        h.Server.Label(Of(h.Server, "Filed"), Label);
        await SyncAsync(h, mia);

        var (_, card) = await h.CallAsync(mia, "trash_mail", new { account = mia.Account, folder = Inbox, ids = new[] { Of(h.Server, "Trashed").GmailId } });
        Assert.Contains("labels", P(P(card, "preview"), "action")!.GetValue<string>());

        var hint = await PostAsync(h, mia, "trash", [await RowAsync(h, mia.Id, Inbox, "Trashed")]);
        Assert.Contains("hint.org.trash_labels_one|n=1|/mail/undo?u=", hint);
        Assert.Equal(Trash, Where(h.Server, "Trashed"));
        Assert.DoesNotContain("Trashed", await CachedAsync(h, mia.Id, Label));
        var step = (await h.Data.Write.QueryAsync("select id from mail_undo", r => r.GetGuid(0), Ct)).Single();
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), step)).Ok);
        Assert.Equal($"{Label}, {Inbox}, {Projects}", Where(h.Server, "Trashed"));

        // moved into a label it had already: the Undo takes the mail back and the label stays
        var moved = await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [Of(h.Server, "Filed").GmailId], Label));
        Assert.Equal(Label, Where(h.Server, "Filed"));
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), moved.Value.Id)).Ok);
        Assert.Equal($"{Label}, {Inbox}", Where(h.Server, "Filed"));
    }

    [Fact]
    public async Task The_Undo_of_a_tidy_move_and_of_a_move_proposal_give_labels_back()
    {
        await using var t = await CleanUpAsync(_ => null, "Tidy");
        t.Server.Label(Of(t.Server, "Tidy"), Label);
        t.Ai.Choose = _ => Label;
        await t.Round.RunAsync(Ct);
        var row = (await t.RunAsync(t.Svc<ReadTidy>(), new Base.Service.None())).Value.Moved.Single();
        Assert.True((await t.RunAsync(t.Svc<UndoTidy>(), row.Id)).Ok);
        Assert.Equal($"{Label}, {Inbox}", Where(t.Server, "Tidy"));

        var (h, mia) = await StartAsync("Proposed");
        await using var second = h;
        h.Server.Label(Of(h.Server, "Proposed"), Label);
        var made = (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey(Inbox, Of(h.Server, "Proposed").GmailId)], Label))).Value;
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash))).Ok);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Ok);
        Assert.Equal($"{Label}, {Inbox}", Where(h.Server, "Proposed"));
    }

    // ---- 6: an Undo that could not look keeps its record ----

    [Fact]
    public async Task An_Undo_whose_second_lookup_failed_keeps_its_record_and_can_be_run_again()
    {
        var (h, mia) = await StartAsync("Moves back", "Back already");
        await using var _ = h;
        var step = await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [Of(h.Server, "Moves back").GmailId, Of(h.Server, "Back already").GmailId], Label));
        await h.Server.MoveAsync(Label, [Of(h.Server, "Back already").Uid], Inbox, Ct);          // the person, in Gmail
        h.Server.FailingFinds.Add(Inbox);

        var half = await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id);
        Assert.True(half.Ok, half.Error?.Code);
        Assert.True(half.Value.Retry);
        Assert.DoesNotContain("could not be found", half.Value.Result);
        h.Server.FailingFinds.Clear();

        var whole = await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id);
        Assert.True(whole.Ok, whole.Error?.Code);
        Assert.Equal((2, 2), (whole.Value.Count, whole.Value.Total));
        Assert.Equal("organize.undo_none", (await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id)).Error!.Code);
    }

    // ---- 7: chosen rows that are not there any more ----

    [Fact]
    public async Task Chosen_rows_that_are_gone_are_counted_and_told_also_for_delete_for_good()
    {
        var (h, mia) = await StartAsync("A", "B", "C", "D", "E");
        await using var _ = h;
        var rows = new List<string>();
        foreach (var s in new[] { "A", "B", "C", "D", "E" }) rows.Add(await RowAsync(h, mia.Id, Inbox, s));
        await h.Data.Write.ExecAsync("delete from mail_header where owner_id = $1 and subject = 'D'", Ct, mia.Id);          // the row does not resolve any more
        h.Server.Mails.RemoveAll(m => m.Subject == "E");          // the row resolves, the mail is gone at Google

        var hint = await PostAsync(h, mia, "archive", rows);
        Assert.Contains("hint.org.archive_gone|n=3,total=5,gone=2|/mail/undo?u=", hint);

        h.Server.Add(Trash, "a@example.com", "X", "Text.");
        h.Server.Add(Trash, "a@example.com", "Y", "Text.");
        await SyncAsync(h, mia);
        var bin = new[] { await RowAsync(h, mia.Id, Trash, "X"), await RowAsync(h, mia.Id, Trash, "Y") };
        h.Server.Mails.RemoveAll(m => m.Subject == "Y");
        Assert.Contains("hint.org.delete_forever_gone|n=1,total=2,gone=1", await PostAsync(h, mia, "delete_forever_yes", bin));
    }

    // ---- 8: the trash of Gmail ----

    [Fact]
    public void On_Gmail_a_label_that_is_only_called_like_the_trash_is_a_label()
    {
        (string, string, FolderAttributes)[] folders = [("INBOX", "INBOX", FolderAttributes.None), ("Bin", "Bin", FolderAttributes.None), ("Trash", "Trash", FolderAttributes.None), ("Sent Mail", "Sent Mail", FolderAttributes.None)];
        var gmail = MailKitServer.RolesOf(folders, gmail: true);
        Assert.Equal("label", gmail["Bin"]);
        Assert.Equal("label", gmail["Trash"]);
        Assert.Equal("sent", gmail["Sent Mail"]);
        Assert.Equal("trash", MailKitServer.RolesOf(folders)["Bin"]);
        Assert.Equal("trash", MailKitServer.RolesOf([("[Gmail]/Bin", "Bin", FolderAttributes.Trash)], gmail: true)["[Gmail]/Bin"]);
    }

    [Fact]
    public async Task Without_a_trash_folder_nothing_is_moved_to_the_trash_or_deleted()
    {
        var h = await ToolHarness.StartAsync();
        await using var _ = h;
        var mia = await h.AddAsync("Mia");
        h.Server.Folders.RemoveAll(f => f.Id == Trash);
        h.Server.Folders.Add(new MailFolder("Trash", "Trash", "label", 0));          // the person's own label of that name
        var inbox = h.Server.Add(Inbox, "a@example.com", "Mine", "Text.");
        var labelled = h.Server.Add("Trash", "a@example.com", "Kept in my label", "Text.");
        await SyncAsync(h, mia);

        Assert.Equal("organize.no_trash", (await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, Inbox, [inbox.GmailId]))).Error!.Code);
        Assert.Equal("organize.no_trash", (await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, "Trash", [labelled.GmailId]))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Empty(h.Server.Deleted);
    }

    // ---- 9: already there ----

    [Fact]
    public async Task A_mail_somebody_else_moved_to_the_target_is_told_as_already_there_and_stays_there()
    {
        var (h, mia) = await StartAsync("Theirs", "Mine");
        await using var _ = h;
        var made = (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey(Inbox, Of(h.Server, "Theirs").GmailId), new MailKey(Inbox, Of(h.Server, "Mine").GmailId)], Projects))).Value;
        await h.Server.MoveAsync(Inbox, [Of(h.Server, "Theirs").Uid], Projects, Ct);

        Assert.Equal(new MoveDone(1, 1, 0), (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash))).Value);
        var back = await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id);
        Assert.Equal((1, 1), (back.Value.Count, back.Value.Total));
        Assert.Equal(Inbox, Where(h.Server, "Mine"));
        Assert.Equal(Projects, Where(h.Server, "Theirs"));
    }

    [Fact]
    public async Task A_tidy_pick_of_a_mail_that_was_filed_already_offers_no_Undo_that_takes_it_out_again()
    {
        await using var t = await TidyKit.StartAsync(Cleanup.Review);
        t.Ai.Choose = _ => Label;
        t.Arrive("Old");
        await t.SyncServerAsync();
        await t.Round.RunAsync(Ct);
        t.Arrive("Theirs");
        await RoundAsync(t);
        var id = (await t.RunAsync(t.Svc<ReadTidy>(), new Base.Service.None())).Value.Proposed.Single().Id;
        await t.Server.MoveAsync(Inbox, [Of(t.Server, "Theirs").Uid], Label, Ct);

        var done = await t.RunAsync(t.Svc<ApplyTidy>(), new TidyDecision(id));
        Assert.Equal((0, 1), (done.Value.Changed, done.Value.Already));
        Assert.Empty((await t.RunAsync(t.Svc<ReadTidy>(), new Base.Service.None())).Value.Moved);
        await t.RunAsync(t.Svc<UndoTidy>(), id);
        Assert.Equal(Label, Where(t.Server, "Theirs"));
        Assert.Single(t.Server.Moves);
    }
}
