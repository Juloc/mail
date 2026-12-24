using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests;

/// <summary>
/// F2: archive, move, trash, restore, delete for good, read and star, with Undo. The mailbox is the fake one; the cache is the real test database. Each test says what the server and the cache hold afterwards.
/// </summary>
public class OrganizeTests
{
    internal const string Inbox = "INBOX", Trash = "[Gmail]/Trash", All = "[Gmail]/All Mail", Label = "Familie";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The account's folders in the cache as the app writes them: one real sync round (so All Mail has no row, and no test acts as if it had).</summary>
    internal static async Task SeedRolesAsync(ToolHarness h, Guid owner, Guid account)
    {
        await using var server = (await h.Fake.OpenAsync(owner, account, Ct))!;
        await h.Kit.App.Services.GetRequiredService<Mail.Sync.SyncRound>().RunAsync(owner, account, server, Ct);
    }

    /// <summary>A mail on the fake server and the same head in the cache.</summary>
    internal static async Task<MailHeader> MailAsync(ToolHarness h, FakeMailServer server, Guid owner, Guid account, string folder, string subject = "Plan", bool seen = false, bool starred = false)
    {
        var m = server.Add(folder, "anna@example.com", subject, "A text.", seen, starred);
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            values ($1, $2, $3, $4, $5, $6, 'anna@example.com', $7, $8, 'A text.', $9, $10, false, 7)
            """, Ct, owner, account, folder, (long)m.Uid, m.GmailId, m.ThreadId, subject, m.Date, seen, starred);
        return m;
    }

    internal static async Task<(ToolHarness H, Person Mia)> StartAsync()
    {
        var h = await ToolHarness.StartAsync();
        var mia = await h.AddAsync("Mia");
        await SeedRolesAsync(h, mia.Id, mia.Account);
        return (h, mia);
    }

    private static async Task<long> CountAsync(ToolHarness h, Guid owner, Guid account, string folder) =>
        (await h.Data.Write.QueryAsync("select count(*) from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3", r => r.GetInt64(0), Ct, owner, account, folder)).Single();

    private static async Task<(bool Seen, bool Starred)> FlagsAsync(ToolHarness h, Guid owner, Guid account, string folder, uint uid) =>
        (await h.Data.Write.QueryAsync("select seen, starred from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3 and uid = $4", r => (r.GetBoolean(0), r.GetBoolean(1)), Ct, owner, account, folder, (long)uid)).Single();

    private static async Task<long> UndosAsync(ToolHarness h) =>
        (await h.Data.Write.QueryAsync("select count(*) from mail_undo", r => r.GetInt64(0), Ct)).Single();

    [Fact]
    public async Task Archive_move_trash_and_restore_change_the_server_and_then_the_cache()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var a = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "A");
        var b = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "B");
        var c = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "C");

        Assert.True((await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [a.GmailId]))).Ok);
        Assert.Contains((Inbox, a.Uid, All), h.Server.Moves);
        Assert.True((await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [b.GmailId], Label))).Ok);
        Assert.Contains((Inbox, b.Uid, Label), h.Server.Moves);
        Assert.True((await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, Inbox, [c.GmailId]))).Ok);
        Assert.Contains((Inbox, c.Uid, Trash), h.Server.Moves);
        Assert.Equal(0, await CountAsync(h, mia.Id, mia.Account, Inbox));            // gone from the cache's inbox (the sync brings them in their new folder)

        // restore: needs mail that is in the trash
        var inTrash = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "T");
        Assert.True((await h.RunAsync(mia, h.Svc<RestoreMail>(), new MailSelection(mia.Account, Trash, [inTrash.GmailId]))).Ok);
        Assert.Contains((Trash, inTrash.Uid, Inbox), h.Server.Moves);
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Trash));          // the restored one has left it; the one trashed above stands there at once
        var d = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "D");
        Assert.Equal("organize.not_in_trash", (await h.RunAsync(mia, h.Svc<RestoreMail>(), new MailSelection(mia.Account, Inbox, [d.GmailId]))).Error!.Code);
        Assert.Equal("organize.not_here", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Trash, [(await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "E")).GmailId]))).Error!.Code);
    }

    [Fact]
    public async Task Read_and_star_change_the_server_and_the_cache_both_ways()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);

        Assert.True((await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.GmailId], true))).Ok);
        Assert.True((await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [m.GmailId], true))).Ok);
        Assert.Equal((true, true), await FlagsAsync(h, mia.Id, mia.Account, Inbox, m.Uid));
        Assert.True(h.Server.Mails.Single().Seen && h.Server.Mails.Single().Starred);

        Assert.True((await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.GmailId], false))).Ok);
        Assert.True((await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [m.GmailId], false))).Ok);
        Assert.Equal((false, false), await FlagsAsync(h, mia.Id, mia.Account, Inbox, m.Uid));
        Assert.False(h.Server.Mails.Single().Seen || h.Server.Mails.Single().Starred);
    }

    [Fact]
    public async Task A_server_error_leaves_the_cache_unchanged_and_answers_a_clear_key()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var t = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "T");
        h.Server.FailWrites = true;

        var results = new[]
        {
            await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId])),
            await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.GmailId], Label)),
            await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId])),
            await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.GmailId], true)),
            await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [m.GmailId], true)),
            await h.RunAsync(mia, h.Svc<RestoreMail>(), new MailSelection(mia.Account, Trash, [t.GmailId])),
        };
        Assert.All(results, r => Assert.Equal("mail.server_failed", r.Error!.Code));
        Assert.Equal("mail.server_failed", (await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [t.GmailId]))).Error!.Code);

        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Inbox));
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Trash));
        Assert.Equal((false, false), await FlagsAsync(h, mia.Id, mia.Account, Inbox, m.Uid));
        Assert.Equal(0, await UndosAsync(h));
    }

    [Fact]
    public async Task Undo_moves_the_mails_back_and_puts_the_flags_back_and_works_once()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        h.Server.PlaceMoves = true;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Moved");
        var s = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Flagged", seen: true);

        var archived = await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId]));
        Assert.Single(h.Server.Mails, x => x.FolderId == All);
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), archived.Value.Id)).Ok);
        Assert.Equal("Moved", Assert.Single(h.Server.Mails, x => x.FolderId == Inbox && x.Subject == "Moved").Subject);        // back in the inbox on the server
        Assert.DoesNotContain(h.Server.Mails, x => x.FolderId == All);
        Assert.Equal("organize.undo_none", (await h.RunAsync(mia, h.Svc<UndoOrganize>(), archived.Value.Id)).Error!.Code);            // used up

        var unread = await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [s.GmailId], false));
        Assert.Equal((false, false), await FlagsAsync(h, mia.Id, mia.Account, Inbox, s.Uid));
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), unread.Value.Id)).Ok);
        Assert.Equal((true, false), await FlagsAsync(h, mia.Id, mia.Account, Inbox, s.Uid));                                        // read again, as it was
        Assert.True(h.Server.Mails.Single(x => x.Subject == "Flagged").Seen);

        var starred = await h.RunAsync(mia, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [s.GmailId], true));
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), starred.Value.Id)).Ok);
        Assert.Equal((true, false), await FlagsAsync(h, mia.Id, mia.Account, Inbox, s.Uid));
        Assert.Equal(0, await UndosAsync(h));
    }

    [Fact]
    public async Task Delete_forever_is_refused_outside_the_trash_and_runs_only_after_the_approved_statement()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var inbox = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var gone = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "Old");

        // not in the trash: refused, nothing deleted
        Assert.Equal("organize.not_in_trash", (await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Inbox, [inbox.GmailId]))).Error!.Code);
        Assert.Empty(h.Server.Deleted);

        // through the tool door without the hub's statement: asks first, nothing happens
        var (isError, body) = await h.CallAsync(mia, "delete_forever", new { account = mia.Account, folder = Trash, ids = new[] { gone.GmailId } });
        Assert.True(isError);
        Assert.Equal("approval_needed", ToolHarness.P(body, "error")!.GetValue<string>());
        Assert.Empty(h.Server.Deleted);
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Trash));

        // what the door runs once the person approved exactly these arguments
        Assert.True((await h.RunAsync(mia, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [gone.GmailId]))).Ok);
        Assert.Equal([(Trash, gone.Uid)], h.Server.Deleted);
        Assert.Equal(0, await CountAsync(h, mia.Id, mia.Account, Trash));
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Inbox));

        // trash_mail is dangerous too: the door asks even for it
        var (trashError, asked) = await h.CallAsync(mia, "trash_mail", new { account = mia.Account, folder = Inbox, ids = new[] { inbox.GmailId } });
        Assert.True(trashError);
        Assert.Equal("approval_needed", ToolHarness.P(asked, "error")!.GetValue<string>());
        Assert.Empty(h.Server.Moves);
    }

    [Fact]
    public async Task Another_person_can_never_act_on_my_mail_or_take_back_my_steps()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var bo = await h.AddAsync("Bo");
        h.Fake.Connect(bo.Id, bo.Account, new FakeMailServer());          // a mailbox of his own
        await SeedRolesAsync(h, bo.Id, bo.Account);
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var t = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "T");
        var step = await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, [m.GmailId], true));
        h.Server.Moves.Clear();

        // Bo names Mia's account: not found, whatever the action
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, [m.GmailId]))).Error!.Code);
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<SetStar>(), new StarChange(mia.Account, Inbox, [m.GmailId], true))).Error!.Code);
        Assert.Equal("mail.account_not_found", (await h.RunAsync(bo, h.Svc<DeleteForever>(), new MailSelection(mia.Account, Trash, [t.GmailId]))).Error!.Code);
        // Bo names his own account but Mia's mail: it is not in his mailbox
        Assert.Equal("organize.moved_on", (await h.RunAsync(bo, h.Svc<TrashMail>(), new MailSelection(bo.Account, Inbox, [m.GmailId]))).Error!.Code);
        Assert.Equal("organize.gone_from_trash", (await h.RunAsync(bo, h.Svc<DeleteForever>(), new MailSelection(bo.Account, Trash, [t.GmailId]))).Error!.Code);
        // Bo cannot take back Mia's step, and cannot find her rows by their ids
        Assert.Equal("organize.undo_none", (await h.RunAsync(bo, h.Svc<UndoOrganize>(), step.Value.Id)).Error!.Code);
        var rowId = (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and uid = $2 and folder_id = $3", r => r.GetGuid(0), Ct, mia.Id, (long)m.Uid, Inbox)).Single();
        Assert.Single((await h.RunAsync(mia, h.Svc<ResolveRows>(), new RowChoice([rowId]))).Value.Mails);
        Assert.Empty((await h.RunAsync(bo, h.Svc<ResolveRows>(), new RowChoice([rowId], Threads: true))).Value.Mails);

        Assert.Empty(h.Server.Moves);
        Assert.Empty(h.Server.Deleted);
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Trash));
        Assert.Equal(1, await UndosAsync(h));                                                                                        // Mia's step is still hers to undo
    }

    [Fact]
    public async Task More_than_a_hundred_mails_and_a_wrong_input_are_refused_before_anything_runs()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);
        var many = Enumerable.Range(1, 101).Select(i => "x" + i).ToArray();

        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, many))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<SetRead>(), new ReadChange(mia.Account, Inbox, many, true))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, []))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(Guid.Empty, Inbox, [m.GmailId]))).Error!.Code);
        Assert.Equal("invalid", (await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.GmailId], ""))).Error!.Code);
        // exactly a hundred passes validation (the mails are not there, so it is "not there", not "invalid")
        Assert.Equal("organize.moved_on", (await h.RunAsync(mia, h.Svc<ArchiveMail>(), new MailSelection(mia.Account, Inbox, many[..100]))).Error!.Code);
        Assert.Empty(h.Server.Moves);
    }

    [Fact]
    public async Task A_move_target_of_another_account_or_an_unknown_folder_is_refused()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var (work, workServer) = await h.AddAccountAsync(mia, "mia.work@example.com");
        workServer.Folders.Add(new MailFolder("Only at work", "Only at work", "label", 0));
        await SeedRolesAsync(h, mia.Id, work);
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox);

        Assert.Equal("mail.no_such_folder", (await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.GmailId], "Only at work"))).Error!.Code);
        Assert.Equal("mail.no_such_folder", (await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.GmailId], "Invented"))).Error!.Code);
        Assert.Equal("organize.same_folder", (await h.RunAsync(mia, h.Svc<MoveMail>(), new MoveSelection(mia.Account, Inbox, [m.GmailId], Inbox))).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Empty(workServer.Moves);
        Assert.Equal(1, await CountAsync(h, mia.Id, mia.Account, Inbox));
    }

    /// <summary>What the browser does: opens a page for the token of its form, then posts the form.</summary>
    private static Task<HttpResponseMessage> PostAsync(ToolHarness h, Person who, string url, Dictionary<string, string> fields) => PostFieldsAsync(h, who, url, fields);

    /// <summary>The same with a list of fields, where a name stands more than once (several chosen rows).</summary>
    internal static async Task<HttpResponseMessage> PostFieldsAsync(ToolHarness h, Person who, string url, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var page = await h.Kit.Client.SendAsync(h.Kit.Get("/", who.Session), Ct);
        var token = System.Text.RegularExpressions.Regex.Match(await page.Content.ReadAsStringAsync(Ct), "name=\"_token\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        var post = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields.Append(new("_token", token))) };
        post.Headers.Add("Cookie", h.Kit.Get("/", who.Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        return await h.Kit.Client.SendAsync(post, Ct);
    }

    [Fact]
    public async Task The_list_posts_act_on_the_chosen_rows_ask_before_a_final_delete_and_lead_back_with_an_Undo()
    {
        var (h, mia) = await StartAsync();
        await using var _ = h;
        var m = await MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Row one");
        var t = await MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "In the bin");
        Guid RowOf(string folder, uint uid) => h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and folder_id = $2 and uid = $3", r => r.GetGuid(0), Ct, mia.Id, folder, (long)uid).Result.Single();

        // the list holds the check box with the row's id and the form posts to the act page
        var list = await (await h.Kit.Client.SendAsync(h.Kit.Get("/", mia.Session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains(RowOf(Inbox, m.Uid).ToString("D"), list);
        Assert.Contains("/mail/act", list);

        // the move asks for the folder first, and nothing moves yet
        var ask = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "move", ["m"] = RowOf(Inbox, m.Uid).ToString("D"), ["next"] = "/" });
        Assert.Equal(System.Net.HttpStatusCode.OK, ask.StatusCode);
        Assert.Contains("name=\"target\"", await ask.Content.ReadAsStringAsync(Ct));
        Assert.Empty(h.Server.Moves);

        // archiving leads back to the list (only a path of this server) and the toast's Undo is in the cookie's hint
        var archived = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "archive", ["m"] = RowOf(Inbox, m.Uid).ToString("D"), ["next"] = "//evil.example.com" });
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, archived.StatusCode);
        Assert.Equal("/", archived.Headers.Location!.OriginalString);
        Assert.Contains((Inbox, m.Uid, All), h.Server.Moves);

        // deleting for good asks once; only the second post deletes
        var confirm = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "delete_forever", ["m"] = RowOf(Trash, t.Uid).ToString("D"), ["next"] = "/trash" });
        Assert.Equal(System.Net.HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("delete_forever_yes", await confirm.Content.ReadAsStringAsync(Ct));
        Assert.Empty(h.Server.Deleted);
        var deleted = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "delete_forever_yes", ["m"] = RowOf(Trash, t.Uid).ToString("D"), ["next"] = "/trash" });
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, deleted.StatusCode);
        Assert.Equal([(Trash, t.Uid)], h.Server.Deleted);

        // no ids, or ids that are not mine: refused, nothing happens
        var none = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "archive", ["next"] = "/" });
        Assert.NotEqual(System.Net.HttpStatusCode.SeeOther, none.StatusCode);
        var strangers = await PostAsync(h, mia, "/mail/act", new() { ["do"] = "trash", ["m"] = Guid.NewGuid().ToString("D"), ["next"] = "/" });
        Assert.Equal("/?gone=mail", strangers.Headers.Location?.OriginalString);          // nothing done; the list says the mail is not there
        Assert.DoesNotContain(h.Server.Moves, x => x.Target == Trash);
    }
}
