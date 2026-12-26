using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Inbox;
using Mail.Organize;
using Mail.Tests.Fakes;
using static Mail.Tests.OrganizeTests;

namespace Mail.Tests;

/// <summary>F2: never the wrong mail (a renumbered folder, a lost answer), an Undo that is honest and seen at once, and approval cards that name the mails.</summary>
public class OrganizeSafetyTests
{
    // own names: inside Mail.Tests the word "Inbox" alone is the namespace of the inbox tests
    private const string Inbox = OrganizeTests.Inbox, Trash = OrganizeTests.Trash, All = OrganizeTests.All, Label = OrganizeTests.Label;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The server renumbers a folder: two mails swap their UIDs, so each cached UID now names the other mail.</summary>
    private static void Swap(FakeMailServer server, MailHeader a, MailHeader b)
    {
        var i = server.Mails.FindIndex(m => m.GmailId == a.GmailId);
        var j = server.Mails.FindIndex(m => m.GmailId == b.GmailId);
        (server.Mails[i], server.Mails[j]) = (server.Mails[i] with { Uid = b.Uid }, server.Mails[j] with { Uid = a.Uid });
    }

    private static async Task<List<string>> CachedAsync(ToolHarness h, Guid owner, string folder) =>
        await h.Data.Write.QueryAsync("select subject from mail_header where owner_id = $1 and folder_id = $2 order by subject", r => r.GetString(0), Ct, owner, folder);

    private static string Where(FakeMailServer server, MailHeader m) => server.Mails.Single(x => x.GmailId == m.GmailId).FolderId;

    [Fact]
    public async Task A_renumbered_folder_delete_move_and_flag_act_on_the_mail_that_was_chosen()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var a = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "A");
        var b = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "B");
        Swap(h.Server, a, b);

        Assert.True((await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [a.GmailId], true))).Ok);
        Assert.True(h.Server.Mails.Single(x => x.GmailId == a.GmailId).Starred);
        Assert.False(h.Server.Mails.Single(x => x.GmailId == b.GmailId).Starred);
        Assert.True((await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [a.GmailId], Label))).Ok);
        Assert.Equal([(Inbox, b.Uid, Label)], h.Server.Moves);                                              // A's UID is the one B had
        Assert.Equal(b.GmailId, Assert.Single(h.Server.Mails, x => x.FolderId == Inbox).GmailId);
        Assert.Equal(["B"], await CachedAsync(h, mia.Id, Inbox));

        var t = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "T");
        var u = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "U");
        Swap(h.Server, t, u);
        Assert.True((await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [t.GmailId]))).Ok);
        Assert.DoesNotContain(h.Server.Mails, x => x.GmailId == t.GmailId);
        Assert.Contains(h.Server.Mails, x => x.GmailId == u.GmailId);
        Assert.Equal(["U"], await CachedAsync(h, mia.Id, Trash));
    }

    [Fact]
    public async Task A_mail_that_is_not_there_or_has_no_id_is_never_replaced_by_the_one_with_its_number()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var kept = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Kept");
        var gone = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Gone");
        h.Server.Mails.RemoveAll(x => x.GmailId == gone.GmailId);
        var other = h.Server.Add(Trash, "eve@example.com", "Another mail", "Text.");
        Assert.Equal(gone.Uid, other.Uid);                                                                  // the server gave the number to another mail

        var both = new MailSelection(mia.Account, Trash, [kept.GmailId, gone.GmailId]);
        var deleted = await h.RunAsync(mia, h.Svc<DeleteForever>(), both);
        Assert.Equal(new DeletedMails(1, 1), deleted.Value);
        Assert.Equal([(Trash, kept.Uid)], h.Server.Deleted);                                                // the chosen one, never the one that has the gone one's number
        Assert.Contains(h.Server.Mails, x => x.GmailId == other.GmailId);
        Assert.Empty(await CachedAsync(h, mia.Id, Trash));
        kept = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Kept");
        h.Server.Deleted.Clear();

        var inbox = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Stale");
        h.Server.Mails[h.Server.Mails.FindIndex(x => x.GmailId == inbox.GmailId)] = inbox with { GmailId = "g999", Subject = "Stranger" };
        Assert.Equal("organize.moved_on", (await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [inbox.GmailId], true))).Error!.Code);
        Assert.Empty(h.Server.FlagChanges);

        await h.Data.Write.ExecAsync("update mail_header set gmail_id = '' where owner_id = $1 and folder_id = $2", Ct, mia.Id, Trash);
        Assert.Equal("organize.no_id", (await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [""]))).Error!.Code);
        Assert.Empty(h.Server.Deleted);
        Assert.Equal(["Kept"], await CachedAsync(h, mia.Id, Trash));
    }

    [Fact]
    public async Task A_second_move_after_a_lost_answer_finds_the_mail_in_its_target_and_offers_its_Undo()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Once");
        var choice = new MailSelection(mia.Account, Inbox, [m.GmailId]);
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<TrashMail>(), choice)).Error!.Code);
        Assert.Equal(["Once"], await CachedAsync(h, mia.Id, Inbox));                                        // a failure keeps the cache

        h.Server.LoseAnswers = false;
        var other = h.Server.Add(Inbox, "eve@example.com", "Another mail", "Text.");
        Assert.Equal(m.Uid, other.Uid);
        var again = await h.RunAsync(mia, h.Svc<TrashMail>(), choice);
        Assert.Equal((1, 0, 0), (again.Value.Count, again.Value.Gone, again.Value.Already));
        Assert.Single(h.Server.Moves);
        Assert.Equal(Inbox, Where(h.Server, other));
        Assert.Equal(Trash, Where(h.Server, m));
        Assert.Empty(await CachedAsync(h, mia.Id, Inbox));
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), again.Value.Id)).Ok);
        Assert.Equal(Inbox, Where(h.Server, m));
    }

    [Fact]
    public async Task A_second_delete_after_a_lost_answer_says_the_mail_is_not_in_the_trash_any_more()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Once");
        var choice = new MailSelection(mia.Account, Trash, [m.GmailId]);
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<DeleteForever>(), choice)).Error!.Code);
        Assert.Equal(["Once"], await CachedAsync(h, mia.Id, Trash));

        h.Server.LoseAnswers = false;
        var other = h.Server.Add(Trash, "eve@example.com", "Another mail", "Text.");
        Assert.Equal(m.Uid, other.Uid);
        var again = await h.RunAsync(mia, h.Svc<DeleteForever>(), choice);
        Assert.Equal("organize.gone_from_trash", again.Error!.Code);
        Assert.DoesNotContain("nothing", again.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Server.Deleted);
        Assert.Equal(other.GmailId, Assert.Single(h.Server.Mails).GmailId);
        Assert.Empty(await CachedAsync(h, mia.Id, Trash));
    }

    [Fact]
    public async Task Undo_of_an_old_archived_mail_brings_it_back_into_the_lists_at_once()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Old one");
        var archived = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId]));
        for (var i = 0; i < 250; i++) h.Server.Add(All, "anna@example.com", "Newer " + i, "Text.");

        var undone = await h.RunAsync(mia, h.Svc<UndoOrganize>(), archived.Value.Id);
        Assert.Equal((1, 1), (undone.Value.Count, undone.Value.Total));
        Assert.Equal(Inbox, Where(h.Server, m));
        Assert.Equal("Old one", Assert.Single((await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("inbox"))).Value.Items.Items).Subject);
        Assert.Equal("Old one", Assert.Single((await h.RunAsync(mia, h.Svc<Mail.Tools.ListMail>(), new Mail.Tools.ListMailInput())).Value.Mails).Subject);

        // the sync had put it into the trash list already: the Undo takes it out there
        var trashed = await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId]));
        await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size) values ($1, $2, $3, 77, $4, 't', 'a', 'Old one', now(), '', false, false, false, 1)",
            Ct, mia.Id, mia.Account, Trash, m.GmailId);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), trashed.Value.Id)).Ok);
        Assert.Empty(await CachedAsync(h, mia.Id, Trash));
        Assert.Equal(["Old one"], await CachedAsync(h, mia.Id, Inbox));
    }

    [Fact]
    public async Task A_partly_found_Undo_says_how_many_and_one_that_finds_nothing_says_so()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        var a = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "A");
        var b = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "B");
        var c = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "C");
        var step = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [a.GmailId, b.GmailId, c.GmailId]));
        h.Server.Mails.RemoveAll(x => x.GmailId == c.GmailId);

        var undone = await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id);
        Assert.Equal((2, 3), (undone.Value.Count, undone.Value.Total));
        Assert.StartsWith("Only 2 of 3 mails", undone.Value.Result);
        Assert.Equal(["A", "B"], await CachedAsync(h, mia.Id, Inbox));

        var again = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [a.GmailId]));
        h.Server.Mails.RemoveAll(x => x.GmailId == a.GmailId);
        Assert.Equal("organize.undo_gone", (await h.RunAsync(mia, h.Svc<UndoOrganize>(), again.Value.Id)).Error!.Code);
    }

    [Fact]
    public async Task An_Undo_whose_answer_was_lost_can_be_tried_again()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Back");
        var step = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId]));
        h.Server.LoseAnswers = true;
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id)).Error!.Code);
        h.Server.LoseAnswers = false;

        var undone = await h.RunAsync(mia, h.Svc<UndoOrganize>(), step.Value.Id);
        Assert.Equal((1, 1), (undone.Value.Count, undone.Value.Total));
        Assert.Equal(["Back"], await CachedAsync(h, mia.Id, Inbox));
        Assert.Equal(2, h.Server.Moves.Count);
    }

    [Fact]
    public async Task Archive_is_only_for_the_inbox_in_the_service_and_on_the_lists()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var label = await MailAsync(h, h.Server, mia.Id, mia.Account, Label, "In a label", starred: true);
        Assert.Equal("organize.not_here", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Label, [label.GmailId]))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Starred one", starred: true);

        async Task<string> PageAsync(string url) => await (await h.Kit.Client.SendAsync(h.Kit.Get(url, mia.Session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("value=\"archive\"", await PageAsync("/"));
        var starred = await PageAsync("/starred");
        Assert.Contains("Starred one", starred);
        Assert.DoesNotContain("value=\"archive\"", starred);
    }

    private static async Task<string> HintAsync(ToolHarness h, Person who, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var answer = await PostFieldsAsync(h, who, "/mail/act", fields);
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, answer.StatusCode);
        return Uri.UnescapeDataString(string.Join('\n', answer.Headers.GetValues("Set-Cookie")));
    }

    private static async Task<string> RowAsync(ToolHarness h, Guid account, string folder) =>
        (await h.Data.Write.QueryAsync("select row_id from mail_header where account_id = $1 and folder_id = $2", r => r.GetGuid(0), Ct, account, folder)).Single().ToString("D");

    [Fact]
    public async Task When_a_later_folder_fails_the_done_ones_are_told_with_their_Undo()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        await MailAsync(h, h.Server, mia.Id, mia.Account, Label, "First");
        await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Second");
        h.Server.FailingWrites.Add(Inbox);                                                                   // "Familie" comes before "INBOX"

        var fields = new[] { await RowAsync(h, mia.Account, Label), await RowAsync(h, mia.Account, Inbox) };
        var post = new List<KeyValuePair<string, string>> { new("do", "trash"), new("next", "/"), new("m", fields[0]), new("m", fields[1]) };
        var hint = await HintAsync(h, mia, post);
        Assert.Contains("hint.org.partly_one|n=1|/mail/undo?u=", hint);
        Assert.Equal(["Second"], await CachedAsync(h, mia.Id, Inbox));
        Assert.Empty(await CachedAsync(h, mia.Id, Label));
    }

    [Fact]
    public async Task When_a_later_folder_fails_a_final_delete_says_so_without_an_Undo()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var (work, workServer) = await h.AddAccountAsync(mia, "mia.work@example.com");
        await SeedRolesAsync(h, mia.Id, work);
        await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Private");
        await MailAsync(h, workServer, mia.Id, work, Trash, "Work");
        // the second account in the order of the ids is the one that fails
        (string.CompareOrdinal(mia.Account.ToString("D"), work.ToString("D")) < 0 ? workServer : h.Server).FailWrites = true;

        var post = new List<KeyValuePair<string, string>> { new("do", "delete_forever_yes"), new("next", "/trash"), new("m", await RowAsync(h, mia.Account, Trash)), new("m", await RowAsync(h, work, Trash)) };
        var hint = await HintAsync(h, mia, post);
        Assert.Contains("hint.org.deleted_partly_one|n=1", hint);
        Assert.DoesNotContain("/mail/undo", hint);
        Assert.Single(await CachedAsync(h, mia.Id, Trash));
    }

    [Fact]
    public async Task The_approval_cards_name_every_mail_of_the_call_and_only_the_callers_own()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var bo = await h.AddAsync("Bo");
        h.Fake.Connect(bo.Id, bo.Account, new FakeMailServer());
        await SeedRolesAsync(h, bo.Id, bo.Account);
        // the worst case for the length: a hundred mails with long texts full of what JSON would write longer
        var subject = string.Concat(Enumerable.Repeat("\"Ä\\\u00a0\ud83d\ude00\n", 30));
        var ids = new List<string>();
        for (var i = 0; i < MailSelection.MaxMails; i++)
            ids.Add((await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, $"N{i:D3} {subject}")).GmailId);
        var one = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "The invoice");

        async Task<JsonNode> PreviewAsync(Person who, string tool, object arguments)
        {
            var (isError, body) = await h.CallAsync(who, tool, arguments);
            Assert.True(isError);
            Assert.Equal("approval_needed", ToolHarness.P(body, "error")!.GetValue<string>());
            return body;
        }

        var deleting = ToolHarness.P(await PreviewAsync(mia, "delete_forever", new { account = mia.Account, folder = Trash, ids }), "preview")!;
        var lines = ToolHarness.P(deleting, "mails")!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        Assert.Equal(MailSelection.MaxMails, lines.Length);
        for (var i = 0; i < MailSelection.MaxMails; i++) Assert.Contains(lines, l => l.Contains($"N{i:D3} ") && l.Contains("anna@example.com"));
        Assert.InRange(deleting.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length, 4000, 7999);
        Assert.Equal("mia@example.com", ToolHarness.P(deleting, "mailbox")!.GetValue<string>());

        var trashing = ToolHarness.P(await PreviewAsync(mia, "trash_mail", new { account = mia.Account, folder = Inbox, ids = new[] { one.GmailId } }), "preview")!;
        Assert.EndsWith("anna@example.com | The invoice", Assert.Single(ToolHarness.P(trashing, "mails")!.AsArray())!.GetValue<string>());

        // another person gets no preview of them, neither by naming the account nor the numbers
        Assert.Null(ToolHarness.P(await PreviewAsync(bo, "trash_mail", new { account = mia.Account, folder = Inbox, ids = new[] { one.GmailId } }), "preview"));
        Assert.Null(ToolHarness.P(await PreviewAsync(bo, "delete_forever", new { account = bo.Account, folder = Trash, ids }), "preview"));
        Assert.Empty(h.Server.Moves);
        Assert.Empty(h.Server.Deleted);
    }
}
