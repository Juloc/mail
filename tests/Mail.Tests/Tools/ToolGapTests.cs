using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Data;
using Base.Service;
using Mail.Compose;
using Mail.Coupons;
using Mail.Data.Mailbox;
using Mail.Logic;
using Mail.Mailboxes;
using Mail.Tests.Mailboxes;
using Mail.Tidy;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using static Mail.Tests.ToolHarness;

namespace Mail.Tests;

/// <summary>
/// What a person can do in Mail is a tool for the AI too (DECISIONS 35): tidy, coupons, undo of a waiting mail, dropping a proposal, the mailbox settings and the thread. Every tool is listed with the right hints, one person never reaches
/// another person's rows, no answer holds the password or the sealed secret, and the undo of each routine tool puts the state back. Made-up mail and a made-up probe only (SEC-06).
/// </summary>
public class ToolGapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ToolHarness> StartAsync(FakeProbe? probe = null) =>
        ToolHarness.StartAsync(b => { if (probe is not null) b.Services.AddSingleton<IMailboxProbe>(probe); });

    /// <summary>tools/list with "all": every tool the person may use, by name, with its hints.</summary>
    private static async Task<Dictionary<string, JsonNode>> ListAsync(ToolHarness h, Person person)
    {
        var rpc = JsonSerializer.Serialize(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list", ["params"] = new { all = true } });
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mcp/v1") { Content = new StringContent(rpc, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + person.Bearer);
        var response = await h.Kit.Client.SendAsync(request, Ct);
        var tools = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["result"]!["tools"]!.AsArray();
        return tools.ToDictionary(t => t!["name"]!.GetValue<string>(), t => t!);
    }

    private static bool Hint(JsonNode tool, string name) => tool["annotations"]![name]!.GetValue<bool>();

    // ---- the list ----

    [Fact]
    public async Task Every_new_tool_is_listed_with_the_right_read_and_destructive_hints()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var list = await ListAsync(h, mia);

        // name: (read only, destructive)
        var expected = new Dictionary<string, (bool Read, bool Destructive)>
        {
            ["read_tidy"] = (true, false), ["read_coupons"] = (true, false), ["read_thread"] = (true, false),
            ["apply_tidy"] = (false, false), ["undo_tidy"] = (false, false), ["finish_coupon"] = (false, false), ["reopen_coupon"] = (false, false),
            ["undo_send"] = (false, false), ["drop_proposal"] = (false, false), ["undo_move_proposal"] = (false, false),
            ["check_mailbox"] = (false, false), ["set_mailbox_options"] = (false, true), ["undo_mailbox_options"] = (false, false),
            ["remove_mailbox"] = (false, true),
            // the three that were dangerous and are routine now, and the one that stays dangerous
            ["draft_proposal"] = (false, false), ["move_proposal"] = (false, false), ["send_proposal"] = (false, true),
            ["propose_send"] = (false, false), ["propose_draft"] = (false, false), ["propose_move"] = (false, false),
        };
        foreach (var (name, hints) in expected)
        {
            Assert.True(list.ContainsKey(name), name + " is not a tool");
            Assert.Equal(hints.Read, Hint(list[name], "readOnlyHint"));
            Assert.Equal(hints.Destructive, Hint(list[name], "destructiveHint"));
        }
        foreach (var read in new[] { "read_tidy", "read_coupons", "read_thread" }) Assert.True(list[read]["_meta"]!["transient"]!.GetValue<bool>(), read + " is not transient");
        Assert.True(list["send_proposal"]["_meta"]!["noUndo"]!.GetValue<bool>());
        Assert.True(list["remove_mailbox"]["_meta"]!["noUndo"]!.GetValue<bool>());
        Assert.Null(list["apply_tidy"]["_meta"]?["noUndo"]);

        // the undo each routine tool names
        Assert.Equal(typeof(DropProposal), h.Svc<ProposeSend>().Info.Undo);
        Assert.Equal(typeof(DropProposal), h.Svc<ProposeDraft>().Info.Undo);
        Assert.Equal(typeof(DropProposal), h.Svc<ProposeMove>().Info.Undo);
        Assert.Equal(typeof(UndoMoveProposal), h.Svc<MoveProposal>().Info.Undo);
        Assert.Equal(typeof(UndoTidy), h.Svc<ApplyTidy>().Info.Undo);
        Assert.Equal(typeof(ReopenCoupon), h.Svc<FinishCoupon>().Info.Undo);
        Assert.Equal(Danger.Dangerous, h.Svc<SetMailboxOptions>().Info.Danger);          // how far the AI tidies by itself is a right: it always asks
        Assert.Equal(Danger.Dangerous, h.Svc<SendProposal>().Info.Danger);
        Assert.True(h.Svc<SendProposal>().Info.NoUndo);
        Assert.Equal(Danger.Dangerous, h.Svc<RemoveMailbox>().Info.Danger);

        // what a person types is never a tool: the save with the password stays out
        Assert.False(list.ContainsKey("save_mailbox"));
        Assert.DoesNotContain(list.Keys, k => k.Contains("password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_write_of_the_new_tools_waits_for_the_approval_through_the_door_and_changes_nothing()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var made = (await h.RunAsync(mia, h.Svc<ProposeDraft>(), new NewMail(["max@example.com"], "Hi", "Text."))).Value;
        foreach (var (tool, args) in new (string, object)[]
        {
            ("drop_proposal", new { id = made.Id }), ("apply_tidy", new { id = Guid.NewGuid() }), ("undo_tidy", new { id = Guid.NewGuid() }), ("finish_coupon", new { id = Guid.NewGuid() }),
            ("reopen_coupon", new { id = Guid.NewGuid() }), ("undo_send", new { id = Guid.NewGuid() }), ("check_mailbox", new { }), ("set_mailbox_options", new { name = "Other" }),
            ("undo_mailbox_options", new { id = Guid.NewGuid() }), ("undo_move_proposal", new { id = made.Id }), ("remove_mailbox", new { account = "mia@example.com" }),
        })
        {
            var (isError, body) = await h.CallAsync(mia, tool, args);
            Assert.True(isError, tool);
            Assert.Equal("approval_needed", P(body, "error")!.GetValue<string>());
        }
        Assert.Equal("open", await h.StateAsync(made.Id));
        Assert.Equal(1, (await h.Data.Write.QueryAsync("select count(*) from mail_account where owner_id = $1", r => r.GetInt64(0), Ct, mia.Id)).Single());
    }

    // ---- tidy ----

    private static async Task<Guid> AddTidyAsync(ToolHarness h, Person who, string gmailId, uint uid, string subject = "Einladung")
    {
        var id = Guid.NewGuid();
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Posteingang', 'inbox') on conflict do nothing", Ct, who.Id, who.Account);
        await h.Data.Write.ExecAsync("insert into mail_tidy (id, owner_id, account_id, uid, gmail_id, target_id, from_text, subject, mail_date, state) values ($1, $2, $3, $4, $5, 'Familie', 'oma@example.com', $6, now(), 'proposed')", Ct, id, who.Id, who.Account, (long)uid, gmailId, subject);
        return id;
    }

    private static async Task<string> TidyStateAsync(ToolHarness h, Guid id) =>
        (await h.Data.Write.QueryAsync("select state from mail_tidy where id = $1", r => r.GetString(0), Ct, id)).Single();

    [Fact]
    public async Task Tidy_proposals_are_read_accepted_dropped_and_taken_back_and_never_reach_another_person()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        h.Server.PlaceMoves = true;
        var first = h.Server.Add("INBOX", "oma@example.com", "Einladung", "Text.");
        var second = h.Server.Add("INBOX", "oma@example.com", "Foto", "Text.");
        var a = await AddTidyAsync(h, mia, first.GmailId, first.Uid, "Einladung");
        var b = await AddTidyAsync(h, mia, second.GmailId, second.Uid, "Foto");

        // read_tidy: Mia's two proposals, Bo's none
        var (_, mine) = await h.CallAsync(mia, "read_tidy");
        Assert.Equal(2, P(mine, "proposed")!.AsArray().Count);
        var (_, theirs) = await h.CallAsync(bo, "read_tidy");
        Assert.Empty(P(theirs, "proposed")!.AsArray());

        // Bo can neither accept, drop nor take back Mia's proposal: not found, nothing moves
        Assert.Equal("tidy.not_open", (await h.RunAsync(bo, h.Svc<ApplyTidy>(), new TidyDecision(a))).Error!.Code);
        Assert.Equal("tidy.not_found", (await h.RunAsync(bo, h.Svc<ApplyTidy>(), new TidyDecision(a, TidyPick.Dismiss))).Error!.Code);
        Assert.Equal("tidy.not_found", (await h.RunAsync(bo, h.Svc<UndoTidy>(), a)).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Equal("proposed", await TidyStateAsync(h, a));

        // accept: the mail moves; the undo puts it back into the inbox, and says so again with an error the second time
        var moved = await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(a));
        Assert.True(moved.Ok, moved.Error?.Code);
        Assert.Equal(1, moved.Value.Changed);
        Assert.Equal("moved", await TidyStateAsync(h, a));
        Assert.Contains(("INBOX", first.Uid, "Familie"), h.Server.Moves);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoTidy>(), a)).Ok);
        Assert.Equal("undone", await TidyStateAsync(h, a));
        Assert.Contains(h.Server.Mails, m => m.FolderId == "INBOX" && m.GmailId == first.GmailId);
        Assert.Equal("tidy.not_found", (await h.RunAsync(mia, h.Svc<UndoTidy>(), a)).Error!.Code);
        Assert.Equal("tidy.not_open", (await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(a))).Error!.Code);          // an undone one is not open again

        // drop: nothing moves; the undo opens it again; a drop of something not open is an error, never ok
        var movesBefore = h.Server.Moves.Count;
        Assert.True((await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(b, TidyPick.Dismiss))).Ok);
        Assert.Equal("dismissed", await TidyStateAsync(h, b));
        Assert.Equal("tidy.not_found", (await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(b, TidyPick.Dismiss))).Error!.Code);
        Assert.Equal(movesBefore, h.Server.Moves.Count);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoTidy>(), b)).Ok);
        Assert.Equal("proposed", await TidyStateAsync(h, b));
        Assert.Equal("tidy.not_found", (await h.RunAsync(mia, h.Svc<UndoTidy>(), b)).Error!.Code);                    // open already: nothing to take back
    }

    [Fact]
    public async Task Apply_tidy_keeps_the_rules_of_the_page_a_level_off_refuses_and_a_mail_that_left_the_inbox_is_dropped()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var mail = h.Server.Add("INBOX", "oma@example.com", "Einladung", "Text.");
        var kept = await AddTidyAsync(h, mia, mail.GmailId, mail.Uid);
        var gone = await AddTidyAsync(h, mia, "g-other", 77, "Gone");
        await h.SetCleanupAsync(mia.Id, mia.Account, Cleanup.Off);
        Assert.Equal("mail.cleanup_off", (await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(kept))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        await h.SetCleanupAsync(mia.Id, mia.Account, Cleanup.Review);
        var run = await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(gone));
        Assert.True(run.Ok);
        Assert.Equal((0, 1), (run.Value.Changed, run.Value.Gone));
        Assert.Equal("dismissed", await TidyStateAsync(h, gone));
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<ApplyTidy>(), new TidyDecision(kept, "delete"))).Error!.Code);
    }

    // ---- coupons ----

    private static async Task<Guid> AddCouponAsync(ToolHarness h, Person who, string shop, string code)
    {
        var id = Guid.NewGuid();
        await h.Data.Write.ExecAsync("insert into mail_coupon (id, owner_id, account_id, gmail_id, subject, kind, shop, code, value, expires) values ($1, $2, $3, $4, 'Angebot', 'coupon', $5, $6, '10 %', '2027-03-31')", Ct, id, who.Id, who.Account, "g-" + shop, shop, code);
        return id;
    }

    [Fact]
    public async Task Coupons_are_read_finished_and_opened_again_and_never_reach_another_person()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var coupon = await AddCouponAsync(h, mia, "Laden A", "SPRING10");

        var (_, mine) = await h.CallAsync(mia, "read_coupons");
        Assert.Equal("Laden A", P(P(mine, "open")!.AsArray().Single(), "shop")!.GetValue<string>());
        var (_, theirs) = await h.CallAsync(bo, "read_coupons");
        Assert.Empty(P(theirs, "open")!.AsArray());

        Assert.Equal("coupons.not_found", (await h.RunAsync(bo, h.Svc<FinishCoupon>(), coupon)).Error!.Code);
        Assert.Equal("coupons.not_found", (await h.RunAsync(bo, h.Svc<ReopenCoupon>(), coupon)).Error!.Code);
        Assert.Equal("coupons.not_found", (await h.RunAsync(mia, h.Svc<ReopenCoupon>(), coupon)).Error!.Code);              // open already: nothing to take back

        Assert.True((await h.RunAsync(mia, h.Svc<FinishCoupon>(), coupon)).Ok);
        var (_, after) = await h.CallAsync(mia, "read_coupons");
        Assert.Empty(P(after, "open")!.AsArray());
        Assert.Equal("coupons.not_found", (await h.RunAsync(bo, h.Svc<ReopenCoupon>(), coupon)).Error!.Code);              // somebody else's used coupon stays used
        Assert.True((await h.RunAsync(mia, h.Svc<ReopenCoupon>(), coupon)).Ok);
        var (_, again) = await h.CallAsync(mia, "read_coupons");
        Assert.Single(P(again, "open")!.AsArray());
        Assert.Equal("coupons.not_found", (await h.RunAsync(mia, h.Svc<ReopenCoupon>(), coupon)).Error!.Code);
    }

    // ---- the outbox ----

    private static async Task<Guid> WaitingMailAsync(ToolHarness h, Person who)
    {
        var id = Guid.NewGuid();
        await h.Data.Write.ExecAsync("insert into mail_outbox (id, owner_id, account_id, payload, due_at) values ($1, $2, $3, '{}'::jsonb, now() + interval '1 hour')", Ct, id, who.Id, who.Account);
        return id;
    }

    [Fact]
    public async Task Undo_send_stops_a_waiting_mail_of_the_caller_once_and_nobody_elses()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var waiting = await WaitingMailAsync(h, mia);
        Assert.Equal("mail.undo_gone", (await h.RunAsync(bo, h.Svc<UndoSend>(), waiting)).Error!.Code);
        Assert.Equal(1, (await h.Data.Write.QueryAsync("select count(*) from mail_outbox where id = $1", r => r.GetInt64(0), Ct, waiting)).Single());
        Assert.True((await h.RunAsync(mia, h.Svc<UndoSend>(), waiting)).Ok);
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_outbox where id = $1", r => r.GetInt64(0), Ct, waiting)).Single());
        Assert.Equal("mail.undo_gone", (await h.RunAsync(mia, h.Svc<UndoSend>(), waiting)).Error!.Code);
        Assert.Empty(h.Server.Sent);
    }

    // ---- proposals ----

    [Fact]
    public async Task Drop_proposal_removes_only_the_callers_own_open_proposal_and_never_one_that_was_run()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var send = (await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "Hi", "Text."))).Value;
        var draft = (await h.RunAsync(mia, h.Svc<ProposeDraft>(), new NewMail(["max@example.com"], "Hi", "Draft."))).Value;

        Assert.Equal("proposal.not_found", (await h.RunAsync(bo, h.Svc<DropProposal>(), send.Id)).Error!.Code);
        Assert.Equal("open", await h.StateAsync(send.Id));
        Assert.True((await h.RunAsync(mia, h.Svc<DropProposal>(), send.Id)).Ok);
        Assert.Equal("dropped", await h.StateAsync(send.Id));
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<DropProposal>(), send.Id)).Error!.Code);
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);
        Assert.Empty(h.Server.Sent);

        Assert.True((await h.RunAsync(mia, h.Svc<DraftProposal>(), new ProposalRun(draft.Id, draft.Hash))).Ok);
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<DropProposal>(), draft.Id)).Error!.Code);          // what was run is not taken back by a drop
        Assert.Equal("done", await h.StateAsync(draft.Id));
    }

    [Fact]
    public async Task A_move_proposal_is_routine_goes_back_with_its_undo_and_never_goes_into_the_trash()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        h.Server.PlaceMoves = true;
        h.Server.Add("INBOX", "a@example.com", "Plan", "Text.");
        await h.SeedFoldersAsync(mia.Id, mia.Account);
        await h.Data.Write.ExecAsync("update mail_sync set role = 'trash' where owner_id = $1 and folder_id = '[Gmail]/Trash'", Ct, mia.Id);          // as the sync writes it
        Assert.Equal(Danger.Routine, h.Svc<MoveProposal>().Info.Danger);

        // the trash is not a target of a move proposal, when it is proposed ...
        var toTrash = await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], "[Gmail]/Trash"));
        Assert.Equal("proposal.use_trash_mail", toTrash.Error!.Code);
        // ... and when an old proposal of it is run (the target's role is read from the server)
        var row = (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], "Familie"))).Value;
        var json = ProposalStore.Canonical(new MovePayload("[Gmail]/Trash", [new MoveItem("INBOX", 1)], mia.Account));
        var oldHash = ProposalStore.HashOf(json);
        await h.Data.Write.ExecAsync("update mail_proposal set payload = $2::text::jsonb, hash = $3 where id = $1", Ct, row.Id, json, oldHash);
        Assert.Equal("proposal.use_trash_mail", (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(row.Id, oldHash))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Equal("open", await h.StateAsync(row.Id));

        // to a label: it runs, and the undo puts the mail back where it was
        var made = (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], "Familie"))).Value;
        Assert.Equal("proposal.nothing_to_undo", (await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Error!.Code);      // not run yet
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash))).Ok);
        Assert.Contains(h.Server.Mails, m => m.FolderId == "Familie");
        Assert.DoesNotContain(h.Server.Mails, m => m.FolderId == "INBOX");
        Assert.Equal("proposal.nothing_to_undo", (await h.RunAsync(bo, h.Svc<UndoMoveProposal>(), made.Id)).Error!.Code);
        Assert.Contains(h.Server.Mails, m => m.FolderId == "Familie");
        Assert.True((await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Ok);
        Assert.Contains(h.Server.Mails, m => m.FolderId == "INBOX");
        Assert.DoesNotContain(h.Server.Mails, m => m.FolderId == "Familie");
        Assert.Equal("proposal.nothing_to_undo", (await h.RunAsync(mia, h.Svc<UndoMoveProposal>(), made.Id)).Error!.Code);      // once
    }

    // ---- the mailboxes ----

    private static async Task<string> SecretAsync(ToolHarness h, Guid account) =>
        Convert.ToBase64String((await h.Data.Write.QueryAsync("select secret from mail_account where id = $1", r => r.GetFieldValue<byte[]>(0), Ct, account)).Single());

    [Fact]
    public async Task Check_mailbox_uses_only_the_stored_password_and_no_answer_holds_a_secret()
    {
        var probe = new FakeProbe();
        await using var h = await StartAsync(probe);
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var sealedSecret = await SecretAsync(h, mia.Account);

        Assert.DoesNotContain(typeof(CheckMailboxInput).GetProperties(), p => p.Name.Contains("pass", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("secret", StringComparison.OrdinalIgnoreCase));
        var ok = await h.RunAsync(mia, h.Svc<CheckMailbox>(), new CheckMailboxInput());
        Assert.True(ok.Ok, ok.Error?.Code);
        Assert.Equal(3, ok.Value.Unread);
        Assert.Equal(("mia@example.com", AccountKit.Password), probe.Asked.Single());              // the stored password opened it, it was never given
        probe.Refuse = "mail.auth_failed";
        var bad = await h.RunAsync(mia, h.Svc<CheckMailbox>(), new CheckMailboxInput("mia@example.com"));
        Assert.Equal("mailbox.auth_failed", bad.Error!.Code);
        probe.Refuse = null;
        foreach (var answer in new[] { JsonSerializer.Serialize(ok.Value), JsonSerializer.Serialize(bad.Error), bad.Error!.Message })
        {
            Assert.DoesNotContain(AccountKit.Password, answer);
            Assert.DoesNotContain(sealedSecret, answer);
        }

        // Bo cannot check Mia's mailbox: not found, and Gmail is not asked
        var asked = probe.Asked.Count;
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<CheckMailbox>(), new CheckMailboxInput("mia@example.com"))).Error!.Code);
        Assert.Equal(asked, probe.Asked.Count);
        Assert.Equal(AccountKit.Password, probe.Asked[0].Password);
    }

    [Fact]
    public async Task Set_mailbox_options_changes_the_settings_checks_the_label_and_its_undo_puts_the_old_values_back()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia", cleanup: Cleanup.Review);
        var bo = await h.AddAsync("Bo");
        await h.SeedFoldersAsync(mia.Id, mia.Account);

        Assert.Equal("mailbox.nothing", (await h.RunAsync(mia, h.Svc<SetMailboxOptions>(), new MailboxOptions())).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<SetMailboxOptions>(), new MailboxOptions(Cleanup: "everything"))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<SetMailboxOptions>(), new MailboxOptions(CouponFolder: "Invented"))).Error!.Code);               // not a label of this mailbox
        Assert.Equal("mailbox.unchanged", (await h.RunAsync(mia, h.Svc<SetMailboxOptions>(), new MailboxOptions(Cleanup: Cleanup.Review))).Error!.Code);
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<SetMailboxOptions>(), new MailboxOptions("mia@example.com", Name: "Hacked"))).Error!.Code);

        var changed = await h.RunAsync(mia, h.Svc<SetMailboxOptions>(), new MailboxOptions(Name: "Arbeit", Cleanup: Cleanup.Off, CouponFolder: "Familie", CouponPromos: true));
        Assert.True(changed.Ok, changed.Error?.Code);
        var now = await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct);
        Assert.Equal(("Arbeit", Cleanup.Off, "Familie", true), (now!.Name, now.Cleanup, now.CouponFolder, now.CouponPromos));
        Assert.Equal("mia@example.com", now.Address);

        // Bo's undo with Mia's change id changes nothing
        Assert.Equal("mailbox.nothing_to_undo", (await h.RunAsync(bo, h.Svc<UndoMailboxOptions>(), changed.Value.Id)).Error!.Code);
        Assert.Equal("Arbeit", (await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct))!.Name);

        Assert.True((await h.RunAsync(mia, h.Svc<UndoMailboxOptions>(), changed.Value.Id)).Ok);
        var back = await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct);
        Assert.Equal(("Privat", Cleanup.Review, "", false), (back!.Name, back.Cleanup, back.CouponFolder, back.CouponPromos));
        Assert.Equal("mailbox.nothing_to_undo", (await h.RunAsync(mia, h.Svc<UndoMailboxOptions>(), changed.Value.Id)).Error!.Code);          // once
        Assert.DoesNotContain(await SecretAsync(h, mia.Account), JsonSerializer.Serialize(changed.Value));
    }

    [Fact]
    public async Task Remove_mailbox_needs_the_approved_statement_and_only_ever_removes_the_callers_own_mailbox()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        await h.SeedFoldersAsync(mia.Id, mia.Account);

        // through the door without a statement: refused, with a preview that names the mailbox; nothing is deleted
        var (isError, body) = await h.CallAsync(mia, "remove_mailbox", new { account = "mia@example.com" });
        Assert.True(isError);
        Assert.Equal("approval_needed", P(body, "error")!.GetValue<string>());
        Assert.Equal("mia@example.com", P(P(body, "preview"), "address")!.GetValue<string>());
        Assert.NotNull(await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct));
        var (_, strangerBody) = await h.CallAsync(bo, "remove_mailbox", new { account = "mia@example.com" });
        Assert.Null(P(strangerBody, "preview"));                               // not even the address of somebody else's mailbox

        // another person's mailbox is not found
        Assert.Equal("mailbox.not_found", (await h.RunAsync(bo, h.Svc<RemoveMailbox>(), new MailboxPick("mia@example.com"))).Error!.Code);
        Assert.Equal("mailbox.not_found", (await h.RunAsync(bo, h.Svc<RemoveMailbox>(), new MailboxPick(mia.Account.ToString("D")))).Error!.Code);
        Assert.NotNull(await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct));

        // the approved run deletes the password row and Mail's copy
        Assert.True((await h.RunAsync(mia, h.Svc<RemoveMailbox>(), new MailboxPick("mia@example.com"))).Ok);
        Assert.Null(await h.Svc<AccountStore>().GetAsync(mia.Id, mia.Account, Ct));
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_sync where account_id = $1", r => r.GetInt64(0), Ct, mia.Account)).Single());
        Assert.NotNull(await h.Svc<AccountStore>().GetAsync(bo.Id, bo.Account, Ct));
        Assert.Equal("mailbox.not_found", (await h.RunAsync(mia, h.Svc<RemoveMailbox>(), new MailboxPick("mia@example.com"))).Error!.Code);
    }

    // ---- the thread ----

    /// <summary>A mail of a conversation: in the fake mailbox and in Mail's copy of the headers.</summary>
    private static async Task<MailHeader> InThreadAsync(ToolHarness h, Person who, string thread, string folder, string text, DateTimeOffset date, string from = "anna@example.com", string subject = "Plan")
    {
        var made = h.Server.Add(folder, from, subject, text, date: date);
        var header = made with { ThreadId = thread };
        var i = h.Server.Mails.FindIndex(m => m.FolderId == made.FolderId && m.Uid == made.Uid);
        h.Server.Mails[i] = header;
        await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, '', false, false, false, 0)",
            Ct, who.Id, who.Account, folder, (long)header.Uid, header.GmailId, thread, from, subject, date);
        return header;
    }

    [Fact]
    public async Task Read_thread_gives_one_conversation_oldest_first_each_message_once_and_leaves_every_mail_unread()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var day = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        await InThreadAsync(h, mia, "T1", "INBOX", "Second answer.", day.AddHours(2), "max@example.com");
        var first = await InThreadAsync(h, mia, "T1", "INBOX", "The first question.", day);
        await InThreadAsync(h, mia, "T2", "INBOX", "Another conversation.", day);
        // the same message is also in All Mail under another UID: it counts once
        var copy = first with { FolderId = "[Gmail]/All Mail", Uid = 9 };
        h.Server.Mails.Add(copy);
        h.Server.Bodies[("[Gmail]/All Mail", 9)] = new MailBody(copy, ["max@example.com"], [], "The first question.", null, []);
        await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date) values ($1, $2, '[Gmail]/All Mail', 9, $3, 'T1', 'anna@example.com', 'Plan', $4)", Ct, mia.Id, mia.Account, first.GmailId, day);

        var (isError, body) = await h.CallAsync(mia, "read_thread", new { thread = "T1" });
        Assert.False(isError);
        var mails = P(body, "mails")!.AsArray();
        Assert.Equal(2, mails.Count);
        Assert.Equal("The first question.", P(mails[0], "text")!.GetValue<string>());
        Assert.Equal("Second answer.", P(mails[1], "text")!.GetValue<string>());
        Assert.Equal(0, P(body, "older")!.GetValue<int>());
        Assert.All(h.Server.Mails, m => Assert.False(m.Seen));
        Assert.DoesNotContain(h.Factory.Calls, c => c.Contains("markSeen=True"));
        Assert.Contains(h.Factory.Calls, c => c.Contains("markSeen=False"));
        Assert.DoesNotContain(h.Factory.Calls, c => c.StartsWith("SetFlags") || c.StartsWith("Move") || c.StartsWith("Send"));

        // Bo has no such conversation, and Mia's account is not his
        Assert.Equal("mail.thread_not_found", (await h.RunAsync(bo, h.Svc<ReadThread>(), new ReadThreadInput("T1"))).Error!.Code);
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<ReadThread>(), new ReadThreadInput("T1", "mia@example.com"))).Error!.Code);
        Assert.Equal("mail.thread_not_found", (await h.RunAsync(mia, h.Svc<ReadThread>(), new ReadThreadInput("nope"))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<ReadThread>(), new ReadThreadInput(""))).Error!.Code);
    }

    [Fact]
    public async Task Read_thread_gives_at_most_twenty_newest_mails_and_eight_thousand_characters_filled_from_the_newest()
    {
        await using var h = await StartAsync();
        var mia = await h.AddAsync("Mia");
        var day = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= 25; i++) await InThreadAsync(h, mia, "LONG", "INBOX", $"Mail {i}.", day.AddMinutes(i));
        var many = await h.RunAsync(mia, h.Svc<ReadThread>(), new ReadThreadInput("LONG"));
        Assert.Equal(20, many.Value.Mails.Count);
        Assert.Equal(5, many.Value.Older);
        Assert.Equal("Mail 6.", many.Value.Mails[0].Text);                 // the oldest of the newest twenty comes first
        Assert.Equal("Mail 25.", many.Value.Mails[^1].Text);

        for (var i = 1; i <= 3; i++) await InThreadAsync(h, mia, "BIG", "INBOX", new string((char)('a' + i), 5000), day.AddMinutes(i));
        var big = await h.RunAsync(mia, h.Svc<ReadThread>(), new ReadThreadInput("BIG"));
        Assert.Equal(ReadThread.MaxText, big.Value.Mails.Sum(m => m.Text.Length));
        Assert.False(big.Value.Mails[^1].TextCut);                        // the newest is whole
        Assert.Equal(5000, big.Value.Mails[^1].Text.Length);
        Assert.Equal(3000, big.Value.Mails[1].Text.Length);
        Assert.True(big.Value.Mails[1].TextCut);
        Assert.Equal(0, big.Value.Mails[0].Text.Length);
    }
}
