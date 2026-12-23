using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Accounts;
using Base.Data;
using Base.Service;
using Microsoft.Extensions.DependencyInjection;
using Mail.Data.Mailbox;
using Mail.Logic;
using Mail.Organize;
using Mail.Tests.Fakes;
using Mail.Tools;
using static Mail.Tests.ToolHarness;

namespace Mail.Tests;

/// <summary>
/// Slice C: the tool door of Mail (DECISIONS 3, 4, 8, 9). The mailbox is the fake one, handed out through <see cref="IMailServerFactory"/> and written down call by call.
/// A call "through the tool door" is a real <c>POST /api/mcp/v1</c> with an access token; a call "as a page would" runs the service as the person without the gate in front, which is what the door does once the hub's statement approved the call.
/// </summary>
public class ToolTests
{
    private const string Trash = "[Gmail]/Trash";
    private const string Label = "Projekte";         // a label the fake mailbox has (added by ProposeMoveAsync); a move proposal never goes into the trash (DECISIONS 35)

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>How the tool door writes an answer: the characters of a text stay as they are.</summary>
    private static readonly JsonSerializerOptions Plain = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static NewMail Letter(string subject = "Dinner", string text = "Dear Max, see you at eight.") =>
        new(["max@example.com"], subject, text, Cc: ["cc@example.com"], InReplyTo: "<abc@example.com>");

    private static async Task<Proposal> ProposeAsync(ToolHarness h, Person who, NewMail mail, bool draft = false)
    {
        var made = draft ? await h.RunAsync(who, h.Svc<ProposeDraft>(), mail) : await h.RunAsync(who, h.Svc<ProposeSend>(), mail);
        Assert.True(made.Ok, made.Error?.Code);
        return made.Value;
    }

    private static async Task<Proposal> ProposeMoveAsync(ToolHarness h, Person who, string target, params MailKey[] mails)
    {
        if (h.Server.Folders.All(f => f.Id != Label)) h.Server.Folders.Add(new MailFolder(Label, Label, "label", 0));
        await h.SeedFoldersAsync(who.Id, who.Account, "INBOX", "Familie", Trash, "Old label", Label);          // propose_move takes only folders the sync cache knows
        var made = await h.RunAsync(who, h.Svc<ProposeMove>(), new NewMove(mails, target));
        Assert.True(made.Ok, made.Error?.Code);
        return made.Value;
    }

    [Fact]
    public async Task A_dangerous_run_without_an_approved_statement_is_refused_through_the_tool_door_and_shows_what_it_would_do()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        h.Server.Add("INBOX", "anna@example.com", "Plan", "A text.");
        var send = await ProposeAsync(h, mia, Letter());
        var draft = await ProposeAsync(h, mia, Letter("Draft one", "Maybe later."), draft: true);
        var move = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g1"));

        var seen = new Dictionary<string, JsonNode>();
        foreach (var (tool, proposal) in new[] { ("send_proposal", send), ("draft_proposal", draft), ("move_proposal", move) })
        {
            var (isError, body) = await h.CallAsync(mia, tool, new { id = proposal.Id, hash = proposal.Hash });
            Assert.True(isError);
            Assert.Equal("approval_needed", P(body, "error")!.GetValue<string>());
            seen[tool] = P(body, "preview")!;                    // the refusal carries the card's preview
        }

        Assert.Empty(h.Server.Sent);
        Assert.Empty(h.Server.Drafts);
        Assert.Empty(h.Server.Moves);
        Assert.Single(h.Server.Mails);
        foreach (var p in new[] { send, draft, move }) Assert.Equal("open", await h.StateAsync(p.Id));
        Assert.Equal("Dear Max, see you at eight.", P(seen["send_proposal"], "text")!.GetValue<string>());
        Assert.Equal("max@example.com", P(seen["send_proposal"], "to")![0]!.GetValue<string>());
        Assert.Equal("Maybe later.", P(seen["draft_proposal"], "text")!.GetValue<string>());
        var moved = P(seen["move_proposal"], "mails")!.AsArray();
        Assert.Single(moved);
        Assert.Equal("anna@example.com", P(moved[0], "from")!.GetValue<string>());
        Assert.Equal("Plan", P(moved[0], "subject")!.GetValue<string>());
        Assert.Equal(Label, P(seen["move_proposal"], "target")!.GetValue<string>());
    }

    [Fact]
    public async Task Every_tool_says_whether_it_goes_out_and_only_sending_and_unsubscribing_do()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var services = h.Kit.App.Services.GetServices<IService>().ToList();
        Assert.Empty(ToolMarks.UnsaidOut(services));
        var goes = services.Where(s => s.Info.GoesOut == true).Select(s => s.GetType().Name).Order().ToList();
        Assert.Equal(["SendProposal", "UnsubscribeSender"], goes);
    }

    [Fact]
    public async Task A_changed_hash_or_a_changed_payload_is_refused_and_nothing_runs()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var send = await ProposeAsync(h, mia, Letter());
        var draft = await ProposeAsync(h, mia, Letter("Other", "Other text."), draft: true);

        var wrongHash = send.Hash[..^1] + (send.Hash[^1] == '0' ? '1' : '0');
        Assert.Equal("proposal.changed", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, wrongHash))).Error!.Code);
        Assert.Equal("proposal.changed", (await h.RunAsync(mia, h.Svc<PreviewSendProposal>(), new ProposalRun(send.Id, wrongHash))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, ""))).Error!.Code);

        // the text changed after the card was shown (the hash column untouched): the hash is worked out again from the payload
        await h.Data.Write.ExecAsync("""update mail_proposal set payload = jsonb_set(payload, '{text}', '"Changed after the card."') where id = $1""", Ct, send.Id);
        Assert.Equal("proposal.changed", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);
        Assert.Equal("proposal.changed", (await h.RunAsync(mia, h.Svc<PreviewSendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);

        // a proposal of another kind is no send proposal
        Assert.Equal("proposal.not_found", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(draft.Id, draft.Hash))).Error!.Code);
        Assert.Equal("proposal.not_found", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(Guid.NewGuid(), send.Hash))).Error!.Code);

        Assert.Empty(h.Server.Sent);
        Assert.Empty(h.Server.Drafts);
        Assert.Equal("open", await h.StateAsync(send.Id));
        Assert.Equal("open", await h.StateAsync(draft.Id));
    }

    [Fact]
    public async Task Another_persons_proposal_is_refused_for_the_run_and_for_the_preview()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var bo = await h.AddAsync("Bo");
        var send = await ProposeAsync(h, mia, Letter());

        Assert.Equal("proposal.not_found", (await h.RunAsync(bo, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);
        Assert.Equal("proposal.not_found", (await h.RunAsync(bo, h.Svc<PreviewSendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);
        var (isError, body) = await h.CallAsync(bo, "send_proposal", new { id = send.Id, hash = send.Hash });
        Assert.True(isError);
        Assert.Null(P(body, "preview"));                          // not even the text of somebody else's mail
        Assert.Empty(h.Server.Sent);
        Assert.Equal("open", await h.StateAsync(send.Id));

        // the owner's own run goes through, once
        Assert.True((await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Ok);
        Assert.Equal(1, await h.SendDueAsync());
        Assert.Single(h.Server.Sent);
    }

    [Fact]
    public async Task A_run_sends_or_drafts_exactly_the_proposed_mail_and_only_once()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var send = await ProposeAsync(h, mia, Letter());
        var draft = await ProposeAsync(h, mia, Letter("Later", "A draft."), draft: true);

        var queued = await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash));
        Assert.Equal("queued", queued.Value.State);
        Assert.Empty(h.Server.Sent);                               // queued, not sent: it leaves through the outbox
        Assert.Equal(1, await h.SendDueAsync());
        var sent = Assert.Single(h.Server.Sent);
        Assert.Equal(new[] { "max@example.com" }, sent.To);
        Assert.Equal(new[] { "cc@example.com" }, sent.Cc);
        Assert.Empty(sent.Bcc);
        Assert.Equal("Dinner", sent.Subject);
        Assert.Equal("Dear Max, see you at eight.", sent.Text);
        Assert.Equal("<abc@example.com>", sent.InReplyTo);
        Assert.Empty(sent.Files);
        Assert.Equal("done", await h.StateAsync(send.Id));
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Error!.Code);
        Assert.Single(h.Server.Sent);

        Assert.True((await h.RunAsync(mia, h.Svc<DraftProposal>(), new ProposalRun(draft.Id, draft.Hash))).Ok);
        Assert.Equal("A draft.", Assert.Single(h.Server.Drafts).Text);
        Assert.Single(h.Server.Sent);                              // a draft is not a send
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<DraftProposal>(), new ProposalRun(draft.Id, draft.Hash))).Error!.Code);

        // a person without an account cannot even propose; an account row whose mailbox is gone takes the mail into the outbox, and the person is told there
        Assert.Equal(0, await h.SendDueAsync());
        var zoe = await h.AddAsync("Zoe", connected: false);
        Assert.Equal("mail.not_connected", (await h.RunAsync(zoe, h.Svc<ProposeSend>(), Letter())).Error!.Code);        // no account at all: nothing to propose through
        await h.Kit.AddAccountAsync(zoe.Id, "zoe@example.com");                                                         // an account row without a mailbox behind it
        var zoes = await ProposeAsync(h, zoe, Letter());
        Assert.True((await h.RunAsync(zoe, h.Svc<SendProposal>(), new ProposalRun(zoes.Id, zoes.Hash))).Ok);
        Assert.Equal(0, await h.SendDueAsync());
        Assert.Equal("failed:no_mailbox", (await h.Data.Write.QueryAsync("select state || ':' || reason from mail_outbox where owner_id = $1", r => r.GetString(0), Ct, zoe.Id)).Single());
    }

    [Fact]
    public async Task With_the_cleanup_off_a_move_is_refused_when_proposed_and_when_run_and_moves_nothing()
    {
        await using var h = await ToolHarness.StartAsync();
        var off = await h.AddAsync("Olga", cleanup: Cleanup.Off);
        await h.SeedFoldersAsync(off.Id, off.Account);
        h.Server.Add("INBOX", "a@example.com", "Plan", "Text.");
        var refused = await h.RunAsync(off, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], Trash));
        Assert.Equal("mail.cleanup_off", refused.Error!.Code);
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_proposal", r => r.GetInt64(0), Ct)).Single());

        // a proposal made under review, the level then set to off: the run refuses, nothing moves, the proposal stays open
        var mia = await h.AddAsync("Mia");
        h.Server.Add("INBOX", "b@example.com", "Plan", "Text.");
        var made = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g1"));
        Assert.Equal("open", await h.StateAsync(made.Id));
        await h.SetCleanupAsync(mia.Id, mia.Account, Cleanup.Off);
        var run = await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash));
        Assert.Equal("mail.cleanup_off", run.Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.DoesNotContain(h.Factory.Calls, c => c.StartsWith("Move"));
        Assert.Equal("open", await h.StateAsync(made.Id));
    }

    [Fact]
    public async Task Under_review_a_move_is_stored_and_nothing_moves_until_the_run()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia", cleanup: Cleanup.Review);
        h.Server.Add("INBOX", "a@example.com", "Plan", "Text.");
        var made = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g1"));
        Assert.Equal("open", await h.StateAsync(made.Id));
        Assert.Empty(h.Server.Moves);
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash))).Ok);
        Assert.Single(h.Server.Moves);
    }

    [Fact]
    public async Task A_proposed_move_never_moves_another_mail_that_got_the_number()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        for (var i = 1; i <= 4; i++) h.Server.Add("INBOX", $"s{i}@example.com", $"Subject {i}", "Text.");
        var made = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g1"), new MailKey("INBOX", "g2"));
        h.Server.Renumber("INBOX");

        var card = await h.RunAsync(mia, h.Svc<PreviewMoveProposal>(), new ProposalRun(made.Id, made.Hash));
        Assert.Equal(["Subject 1", "Subject 2"], card.Value.Mails.Select(m => m.Subject).Order());          // the card names the mails that were meant, not what has their numbers now
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(made.Id, made.Hash))).Ok);
        Assert.Equal(["Subject 3", "Subject 4"], h.Server.Mails.Where(m => m.FolderId == "INBOX").Select(m => m.Subject).Order());             // exactly the meant ones left
    }

    [Fact]
    public async Task A_target_that_is_not_a_folder_of_the_account_is_refused_and_nothing_is_stored()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var zoe = await h.AddAsync("Zoe");
        await h.SeedFoldersAsync(mia.Id, mia.Account);
        await h.SeedFoldersAsync(zoe.Id, zoe.Account, "Zoes label");
        h.Server.Add("INBOX", "a@example.com", "Plan", "Text.");
        Assert.Equal("mail.no_such_folder", (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], "Invented"))).Error!.Code);
        Assert.Equal("mail.no_such_folder", (await h.RunAsync(mia, h.Svc<ProposeMove>(), new NewMove([new MailKey("INBOX", "g1")], "Zoes label"))).Error!.Code);   // another person's label
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_proposal", r => r.GetInt64(0), Ct)).Single());
    }

    [Fact]
    public async Task List_folders_tells_the_cleanup_level_of_each_account()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia", cleanup: Cleanup.Review);
        await h.AddAccountAsync(mia, "mia.work@example.com");
        var (isError, body) = await h.CallAsync(mia, "list_folders");
        Assert.False(isError);
        Assert.Equal("review", P(P(body, "accounts")!.AsArray().Single(a => P(a, "account")!.GetValue<string>() == "mia@example.com"), "cleanup")!.GetValue<string>());
    }

    [Fact]
    public async Task A_group_move_moves_exactly_the_listed_mails_and_nothing_else()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        for (var i = 1; i <= 5; i++) h.Server.Add("INBOX", $"s{i}@example.com", $"Subject {i}", "Text.");
        h.Server.Add("Familie", "oma@example.com", "Photos", "Text.");

        var group = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g3"), new MailKey("Familie", "g6"), new MailKey("INBOX", "g1"), new MailKey("INBOX", "g3"));
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(group.Id, group.Hash))).Ok);

        Assert.Equal(new HashSet<(string, uint, string)> { ("INBOX", 1, Label), ("INBOX", 3, Label), ("Familie", 1, Label) }, h.Server.Moves.ToHashSet());
        Assert.Equal(3, h.Server.Moves.Count);                     // the mail named twice moved once
        Assert.Equal(new HashSet<uint> { 2, 4, 5 }, h.Server.Mails.Where(m => m.FolderId == "INBOX").Select(m => m.Uid).ToHashSet());
        Assert.Equal("done", await h.StateAsync(group.Id));
        Assert.Equal("proposal.not_open", (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(group.Id, group.Hash))).Error!.Code);
        Assert.Equal(3, h.Server.Moves.Count);

        // one group has one hash, whatever the order the mails were named in
        var a = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g2"), new MailKey("INBOX", "g4"));
        var b = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g4"), new MailKey("INBOX", "g2"));
        Assert.Equal(a.Hash, b.Hash);
        Assert.NotEqual(a.Id, b.Id);

        // a mail that is gone, or a target that is gone: nothing moves and the proposal stays open
        var gone = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g2"), new MailKey("INBOX", "g99"));
        Assert.Equal("proposal.mail_gone", (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(gone.Id, gone.Hash))).Error!.Code);
        var nowhere = await ProposeMoveAsync(h, mia, "Old label", new MailKey("INBOX", "g4"));          // in the cache, gone at the server
        Assert.Equal("proposal.folder_gone", (await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(nowhere.Id, nowhere.Hash))).Error!.Code);
        Assert.Equal(3, h.Server.Moves.Count);
        Assert.Equal("open", await h.StateAsync(gone.Id));
        Assert.Equal("open", await h.StateAsync(nowhere.Id));
        Assert.Equal(3, h.Server.Mails.Count(m => m.FolderId == "INBOX"));
    }

    [Fact]
    public async Task The_read_tools_work_through_the_tool_door_and_leave_every_mail_unread()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var viewer = await h.AddAsync("Vic", "viewer");
        var zoe = await h.AddAsync("Zoe", connected: false);
        h.Server.Add("INBOX", "anna@example.com", "Plan for Sunday", "First text.");
        h.Server.Add("INBOX", "bert@example.com", "Invoice", "Second text.");
        h.Server.Add("INBOX", "carl@example.com", "Hello", "Third text.");
        h.Server.Bodies[("INBOX", 2)] = h.Server.Bodies[("INBOX", 2)] with { Attachments = [new MailAttachment("2", "invoice.pdf", "application/pdf", 1234)] };

        var (folderError, folders) = await h.CallAsync(mia, "list_folders");
        Assert.False(folderError);
        Assert.Equal(5, P(folders, "folders")!.AsArray().Count);          // All Mail is offered as no list

        var (_, all) = await h.CallAsync(mia, "list_mail", new { folder = "INBOX" });
        Assert.Equal(3, P(all, "mails")!.AsArray().Count);
        Assert.Equal(3, P(all, "next")!.GetValue<int>());
        var (_, newer) = await h.CallAsync(viewer, "list_mail", new { folder = "INBOX", since = 1, max = 5 });         // a viewer reads too
        Assert.Equal(2, P(newer, "mails")!.AsArray().Count);
        Assert.True((await h.CallAsync(mia, "list_mail", new { folder = "INBOX", max = 51 })).IsError);                // at most 50

        var (_, found) = await h.CallAsync(mia, "search_mail", new { query = "invoice" });
        Assert.Equal("Invoice", P(P(found, "mails")![0], "subject")!.GetValue<string>());

        var (readError, mail) = await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 2 });
        Assert.False(readError);
        Assert.Equal("Second text.", P(mail, "text")!.GetValue<string>());
        var attachment = P(mail, "attachments")![0]!;
        Assert.Equal("invoice.pdf", P(attachment, "name")!.GetValue<string>());
        Assert.Equal(1234, P(attachment, "size")!.GetValue<int>());
        Assert.True((await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 77 })).IsError);

        var (noMailbox, refused) = await h.CallAsync(zoe, "list_folders");
        Assert.True(noMailbox);
        Assert.Equal("mail.not_connected", P(refused, "error")!.GetValue<string>());

        Assert.All(h.Server.Mails, m => Assert.False(m.Seen));
        Assert.All(h.Server.Mails, m => Assert.False(m.Starred));
        Assert.DoesNotContain(h.Factory.Calls, c => c.Contains("markSeen=True"));
        Assert.Contains("Body:INBOX:2:markSeen=False", h.Factory.Calls);
        Assert.DoesNotContain(h.Factory.Calls, c => c.StartsWith("Attachment"));               // never a byte of an attachment
    }

    [Fact]
    public async Task No_tool_sets_seen_or_starred()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        h.Server.Add("INBOX", "anna@example.com", "One", "Text one.");
        h.Server.Add("INBOX", "bert@example.com", "Two", "Text two.", seen: true, starred: true);
        h.Server.Add("INBOX", "carl@example.com", "Three", "Text three.");

        await h.CallAsync(mia, "list_folders");
        await h.CallAsync(mia, "list_mail", new { folder = "INBOX" });
        await h.CallAsync(mia, "search_mail", new { query = "Text" });
        await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 1 });
        await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 2 });
        var send = await ProposeAsync(h, mia, Letter());
        var draft = await ProposeAsync(h, mia, Letter("D", "Draft."), draft: true);
        var move = await ProposeMoveAsync(h, mia, Label, new MailKey("INBOX", "g3"));
        await h.RunAsync(mia, h.Svc<PreviewMoveProposal>(), new ProposalRun(move.Id, move.Hash));
        Assert.True((await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(send.Id, send.Hash))).Ok);
        Assert.True((await h.RunAsync(mia, h.Svc<DraftProposal>(), new ProposalRun(draft.Id, draft.Hash))).Ok);
        Assert.True((await h.RunAsync(mia, h.Svc<MoveProposal>(), new ProposalRun(move.Id, move.Hash))).Ok);

        Assert.DoesNotContain(h.Factory.Calls, c => c.StartsWith("SetFlags"));
        Assert.DoesNotContain(h.Factory.Calls, c => c.Contains("markSeen=True"));
        Assert.Contains(h.Factory.Calls, c => c.StartsWith("Move:"));
        var one = h.Server.Mails.Single(m => m.FolderId == "INBOX" && m.Uid == 1);
        var two = h.Server.Mails.Single(m => m.FolderId == "INBOX" && m.Uid == 2);
        Assert.False(one.Seen);
        Assert.False(one.Starred);
        Assert.True(two.Seen);                                                                  // what the person set stays as it was
        Assert.True(two.Starred);
    }

    [Fact]
    public async Task A_proposal_comes_back_with_a_hash_the_model_can_read_and_that_is_the_sha256_of_its_canonical_payload()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await using (var tx = await SqlTx.BeginAsync(h.Data.Write, Ct))
        {
            await FreedToolStore.SetAsync(tx, mia.Id, "propose_send", FreedMode.Free, DateTimeOffset.UtcNow, Ct);          // the person freed this one routine tool
            await tx.CommitAsync(Ct);
        }

        var (isError, body) = await h.CallAsync(mia, "propose_send", new { to = new[] { "max@example.com" }, subject = "Hi", text = "Hello" });
        Assert.False(isError, body.ToJsonString());
        var hash = P(body, "hash")!.GetValue<string>();
        var id = Guid.Parse(P(body, "id")!.GetValue<string>());
        Assert.NotEqual("[removed]", hash);                                                     // the door's net for secrets must not eat the hash
        Assert.StartsWith("sha256:", hash);
        Assert.Equal(7 + 64, hash.Length);
        var canonical = $$"""{"to":["max@example.com"],"cc":[],"bcc":[],"subject":"Hi","text":"Hello","inReplyTo":null,"accountId":"{{mia.Account:D}}"}""";
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), hash);
        var stored = Assert.Single(await h.Data.Write.QueryAsync("select hash, state from mail_proposal where id = $1 and owner_id = $2", r => (r.GetString(0), r.GetString(1)), Ct, id, mia.Id));
        Assert.Equal((hash, "open"), stored);
        Assert.Equal(hash, ProposalStore.HashOf(canonical));

        // the same mail again: the same hash, another proposal
        var (_, again) = await h.CallAsync(mia, "propose_send", new { to = new[] { "max@example.com" }, subject = "Hi", text = "Hello" });
        Assert.Equal(hash, P(again, "hash")!.GetValue<string>());
        Assert.NotEqual(id.ToString(), P(again, "id")!.GetValue<string>());

        // not freed: a routine write asks first, as base says
        var (notFreed, asked) = await h.CallAsync(mia, "propose_draft", new { to = new[] { "max@example.com" }, subject = "Hi", text = "Hello" });
        Assert.True(notFreed);
        Assert.Equal("approval_needed", P(asked, "error")!.GetValue<string>());
    }

    [Fact]
    public async Task A_proposal_over_the_limits_or_with_a_wrong_address_is_refused_and_a_viewer_cannot_propose()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var viewer = await h.AddAsync("Vic", "viewer");

        async Task<string> FieldAsync(NewMail mail, string field)
        {
            var r = await h.RunAsync(mia, h.Svc<ProposeSend>(), mail);
            Assert.Equal("invalid", r.Error!.Code);
            return r.Error!.Fields![field];
        }

        Assert.Equal("required", await FieldAsync(new NewMail([], "S", "T"), "to"));
        Assert.Equal("invalid", await FieldAsync(new NewMail(["no-at-sign"], "S", "T"), "to"));
        Assert.Equal("invalid", await FieldAsync(new NewMail(["a@example.com\nBcc: x@example.com"], "S", "T"), "to"));          // no header can be smuggled in
        Assert.Equal("invalid", await FieldAsync(new NewMail(["a@example.com"], "S", "T", Bcc: ["b@example"]), "bcc"));
        Assert.Equal("too_long", await FieldAsync(new NewMail(Enumerable.Range(0, 21).Select(i => $"p{i}@example.com").ToList(), "S", "T"), "to"));
        Assert.Equal("too_long", await FieldAsync(new NewMail(["a@example.com"], "S", new string('t', NewMail.MaxText + 1)), "text"));
        Assert.Equal("invalid", await FieldAsync(new NewMail(["a@example.com"], "line one\nline two", "T"), "subject"));
        Assert.Equal("required", await FieldAsync(new NewMail(["a@example.com"], "S", " "), "text"));

        async Task<string> MoveFieldAsync(NewMove move)
        {
            var r = await h.RunAsync(mia, h.Svc<ProposeMove>(), move);
            Assert.Equal("invalid", r.Error!.Code);
            return r.Error!.Fields!["mails"];
        }

        Assert.Equal("required", await MoveFieldAsync(new NewMove([], Trash)));
        Assert.Equal("too_long", await MoveFieldAsync(new NewMove(Enumerable.Range(1, 41).Select(i => new MailKey("INBOX", "g" + i)).ToList(), Trash)));
        Assert.Equal("invalid", await MoveFieldAsync(new NewMove([new MailKey("INBOX", new string('x', MailSelection.MaxId + 1))], Trash)));
        Assert.Equal("invalid", await MoveFieldAsync(new NewMove([new MailKey(Trash, "g1")], Trash)));                // already in the target
        Assert.Equal(0, (await h.Data.Write.QueryAsync("select count(*) from mail_proposal", r => r.GetInt64(0), Ct)).Single());

        Assert.Equal("forbidden", (await h.RunAsync(viewer, h.Svc<ProposeSend>(), Letter())).Error!.Code);
        Assert.Equal("forbidden", (await h.RunAsync(viewer, h.Svc<SendProposal>(), new ProposalRun(Guid.NewGuid(), "sha256:x"))).Error!.Code);
    }

    [Fact]
    public async Task A_preview_of_the_largest_proposal_stays_under_8000_characters()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");

        string Address(int i) => new string('a', 90) + i.ToString("D2") + "@e.com";
        var big = new NewMail(Enumerable.Range(0, 8).Select(Address).ToList(), new string('s', NewMail.MaxSubject), new string('t', NewMail.MaxText),
            Cc: Enumerable.Range(8, 6).Select(Address).ToList(), Bcc: Enumerable.Range(14, 6).Select(Address).ToList(), InReplyTo: "<" + new string('i', 190) + ">");
        var send = await ProposeAsync(h, mia, big);
        var mailPreview = await h.RunAsync(mia, h.Svc<PreviewSendProposal>(), new ProposalRun(send.Id, send.Hash));
        Assert.True(mailPreview.Ok, mailPreview.Error?.Code);
        Assert.InRange(JsonSerializer.Serialize(mailPreview.Value, Plain).Length, 4000, 7999);
        Assert.Equal(new string('t', NewMail.MaxText), mailPreview.Value.Text);                 // the whole text, not a cut

        var refs = new List<MailKey>();
        for (var i = 0; i < NewMove.MaxMails; i++)
        {
            var folder = new string('f', NewMove.MaxFolder - 2) + i.ToString("D2");
            var made = h.Server.Add(folder, new string('x', 100) + "@example.com", new string('y', 200), "Text.");
            refs.Add(new MailKey(folder, made.GmailId));
        }
        var move = await ProposeMoveAsync(h, mia, Trash, [.. refs]);
        var movePreview = await h.RunAsync(mia, h.Svc<PreviewMoveProposal>(), new ProposalRun(move.Id, move.Hash));
        Assert.True(movePreview.Ok, movePreview.Error?.Code);
        Assert.Equal(NewMove.MaxMails, movePreview.Value.Mails.Count);                          // every mail of the group is listed
        Assert.All(movePreview.Value.Mails, m => Assert.True(m.Found));
        Assert.InRange(JsonSerializer.Serialize(movePreview.Value, Plain).Length, 4000, 7999);
    }

    // R2: several accounts of one person

    [Fact]
    public async Task Two_accounts_of_one_person_both_appear_in_list_and_search_and_a_stranger_sees_none_of_them()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");                                                  // account 1: the shared fake, mia.@example.com
        var (_, work) = await h.AddAccountAsync(mia, "mia.work@example.com");
        var ben = await h.AddAsync("Ben");
        var benBox = new FakeMailServer();
        h.Fake.Connect(ben.Id, ben.Account, benBox);                                        // Ben's account has a mailbox of its own
        h.Server.Add("INBOX", "anna@example.com", "Private invoice", "Home text.", date: DateTimeOffset.UnixEpoch.AddDays(20001));
        work.Add("INBOX", "boss@example.com", "Work invoice", "Office text.", date: DateTimeOffset.UnixEpoch.AddDays(20002));
        benBox.Add("INBOX", "ben@example.com", "Ben only", "Ben text.");

        var (_, list) = await h.CallAsync(mia, "list_mail", new { folder = "INBOX" });
        var subjects = P(list, "mails")!.AsArray().Select(m => P(m, "subject")!.GetValue<string>()).ToList();
        Assert.Equal(["Work invoice", "Private invoice"], subjects.Where(x => x.Contains("invoice")).ToList());      // merged, newest first
        Assert.Equal(new[] { "mia.work@example.com", "mia@example.com" }.Order(), P(list, "mails")!.AsArray().Select(m => P(m, "account")!.GetValue<string>()).Distinct().Order());

        var (_, found) = await h.CallAsync(mia, "search_mail", new { query = "invoice" });
        Assert.Equal(["Work invoice", "Private invoice"], P(found, "mails")!.AsArray().Select(m => P(m, "subject")!.GetValue<string>()));
        var (_, onlyWork) = await h.CallAsync(mia, "search_mail", new { query = "invoice", account = "MIA.WORK@example.com" });
        Assert.Equal("Work invoice", Assert.Single(P(onlyWork, "mails")!.AsArray())!["subject"]!.GetValue<string>());
        var (_, folders) = await h.CallAsync(mia, "list_folders");
        Assert.Equal(10, P(folders, "folders")!.AsArray().Count);          // five of each account: All Mail is no list

        // Ben's own account holds only his mail: nothing of Mia's accounts shows, by address or by id
        var (_, benFound) = await h.CallAsync(ben, "search_mail", new { query = "invoice" });
        Assert.Empty(P(benFound, "mails")!.AsArray());
        var (stranger, refused) = await h.CallAsync(ben, "list_mail", new { folder = "INBOX", account = "mia.work@example.com" });
        Assert.True(stranger);
        Assert.Equal("mail.account_not_found", P(refused, "error")!.GetValue<string>());
    }

    [Fact]
    public async Task Read_mail_with_another_persons_account_is_not_found_and_needs_an_account_when_there_are_several()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var ben = await h.AddAsync("Ben");
        var (workId, work) = await h.AddAccountAsync(mia, "mia.work@example.com");
        work.Add("INBOX", "boss@example.com", "Secret plan", "Office text.");
        h.Server.Add("INBOX", "ben@example.com", "Hello", "Ben text.");

        foreach (var account in new[] { "mia.work@example.com", workId.ToString() })
        {
            var (bad, body) = await h.CallAsync(ben, "read_mail", new { folder = "INBOX", uid = 1, account });
            Assert.True(bad);
            Assert.Equal("mail.account_not_found", P(body, "error")!.GetValue<string>());       // not yours looks like gone
        }
        var (_, ok) = await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 1, account = workId.ToString() });
        Assert.Equal("Office text.", P(ok, "text")!.GetValue<string>());
        Assert.Equal("mia.work@example.com", P(P(ok, "mail"), "account")!.GetValue<string>());
        var (needs, why) = await h.CallAsync(mia, "read_mail", new { folder = "INBOX", uid = 1 });
        Assert.True(needs);
        Assert.Equal("mail.account_needed", P(why, "error")!.GetValue<string>());
        Assert.DoesNotContain(h.Factory.Calls, c => c.Contains("markSeen=True"));
    }

    [Fact]
    public async Task A_proposal_names_its_account_in_its_hash_and_with_several_accounts_a_new_mail_must_say_which()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var (_, work) = await h.AddAccountAsync(mia, "mia.work@example.com");

        var unsure = await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "S", "T"));
        Assert.Equal("mail.account_needed", unsure.Error!.Code);
        var reply = await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "S", "T", InReplyTo: "<a@example.com>"));
        Assert.Equal("mail.account_needed", reply.Error!.Code);                             // a reply that says nothing about the mail it answers does not guess
        reply = await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "S", "T", InReplyTo: "<a@example.com>", Account: "mia@example.com"));
        Assert.True(reply.Ok);
        var viaWork = await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "S", "T", Account: "mia.work@example.com"));
        Assert.True(viaWork.Ok);
        Assert.NotEqual(reply.Value.Hash, viaWork.Value.Hash);
        Assert.Equal("mail.account_not_found", (await h.RunAsync(mia, h.Svc<ProposeSend>(), new NewMail(["max@example.com"], "S", "T", Account: "nobody@example.com"))).Error!.Code);

        var preview = await h.RunAsync(mia, h.Svc<PreviewSendProposal>(), new ProposalRun(viaWork.Value.Id, viaWork.Value.Hash));
        Assert.Equal("mia.work@example.com", preview.Value.From);
        Assert.True((await h.RunAsync(mia, h.Svc<SendProposal>(), new ProposalRun(viaWork.Value.Id, viaWork.Value.Hash))).Ok);
        Assert.Equal(1, await h.SendDueAsync());
        Assert.Single(h.Fake.Accounts.Values.Single(a => a.Server != h.Server).Server.Sent);       // it left through the work account's server
        Assert.Empty(h.Server.Sent);
    }

    private static Task CacheAsync(ToolHarness h, Guid owner, Guid account, string folder, long uid) =>
        h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, date) values ($1, $2, $3, $4, now())", TestContext.Current.CancellationToken, owner, account, folder, uid);

    [Fact]
    public async Task A_reply_goes_out_from_the_account_that_received_the_mail_and_an_unknown_or_foreign_mail_decides_nothing()
    {
        await using var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        var ben = await h.AddAsync("Ben");
        var (workId, _) = await h.AddAccountAsync(mia, "mia.work@example.com");
        await CacheAsync(h, mia.Id, workId, "INBOX", 7);                                     // a mail in the second account (the first by name is mia@example.com)
        await CacheAsync(h, ben.Id, ben.Account, "INBOX", 9);                                // Ben's mail

        var mail = new NewMail(["max@example.com"], "S", "T", InReplyTo: "<a@example.com>", ReplyTo: new MailRef("INBOX", 7));
        var made = await h.RunAsync(mia, h.Svc<ProposeSend>(), mail);
        Assert.True(made.Ok);
        var preview = await h.RunAsync(mia, h.Svc<PreviewSendProposal>(), new ProposalRun(made.Value.Id, made.Value.Hash));
        Assert.Equal("mia.work@example.com", preview.Value.From);
        Assert.True((await h.RunAsync(mia, h.Svc<ProposeDraft>(), mail)).Ok);

        var unknown = await h.RunAsync(mia, h.Svc<ProposeSend>(), mail with { ReplyTo = new MailRef("INBOX", 99) });
        Assert.Equal("mail.account_needed", unknown.Error!.Code);
        var foreign = await h.RunAsync(mia, h.Svc<ProposeSend>(), mail with { ReplyTo = new MailRef("INBOX", 9) });
        Assert.Equal("mail.account_needed", foreign.Error!.Code);                            // Ben's mail never decides Mia's account
    }
}
