using System.Text;
using Mail.Data.Mailbox;

namespace Mail.Tests.Mailbox;

/// <summary>The real server (MailKit) against GreenMail in a probe container. Each test has its own person on the server, so the tests do not disturb each other.</summary>
[Collection(GreenMailCollection.Name)]
public sealed class MailKitServerTests(GreenMailFixture gm)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<(MailAccount Account, MailKitServer Server)> PersonAsync(params string[] folders)
    {
        gm.RequireDocker();
        var account = gm.NextAccount();
        if (folders.Length > 0) await gm.CreateFoldersAsync(account, folders);
        return (account, await gm.OpenAsync(account));
    }

    private static async Task<MailFolder> RoleAsync(IMailServer server, string role) => (await server.FoldersAsync(Ct)).Single(f => f.Role == role);

    [Fact]
    public async Task The_search_finds_the_mails_with_the_header_List_Unsubscribe_alone()
    {
        var (account, server) = await PersonAsync();
        await using var _ = server;
        await gm.DeliverAsync(account, "plain", "text");
        await gm.DeliverListAsync(account, "list");
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var mails = await server.HeadersAsync(inbox, 0, 10, Ct);

        var hits = await server.UnsubscribableAsync(inbox, 1, mails.Max(m => m.Uid), Ct);
        Assert.Equal([mails.Single(m => m.Subject == "list").Uid], hits.Uids);
        Assert.Empty((await server.UnsubscribableAsync(inbox, 1, mails.Min(m => m.Uid), Ct)).Uids);
        Assert.Equal(new ListHeaders("<mailto:leave@example.com>", "List-Unsubscribe=One-Click", "mx.google.com; dkim=fail header.i=@example.com"), await server.ListHeadersAsync(inbox, mails.Single(m => m.Subject == "list").Uid, Ct));
        Assert.Equal(new ListHeaders(null, null), await server.ListHeadersAsync(inbox, mails.Single(m => m.Subject == "plain").Uid, Ct));
    }

    [Fact]
    public async Task Folders_get_their_roles_and_the_unread_count()
    {
        var (account, server) = await PersonAsync("Drafts", "Sent", "Trash", "Receipts");
        await using var _ = server;
        await gm.DeliverAsync(account, "one", "text");
        await gm.DeliverAsync(account, "two", "text");

        var folders = await server.FoldersAsync(Ct);
        Assert.Equal(2, folders.Single(f => f.Role == "inbox").Unread);
        Assert.Equal("Drafts", folders.Single(f => f.Role == "drafts").Id);
        Assert.Equal("Sent", folders.Single(f => f.Role == "sent").Id);
        Assert.Equal("Trash", folders.Single(f => f.Role == "trash").Id);
        var label = folders.Single(f => f.Role == "label");
        Assert.Equal("Receipts", label.Name);
        Assert.All(folders.Where(f => f.Role != "inbox"), f => Assert.Equal(0, f.Unread));
    }

    [Fact]
    public async Task Headers_come_since_a_uid_oldest_first_with_the_short_snippet()
    {
        var (account, server) = await PersonAsync();
        await using var _ = server;
        var longText = "Dear reader, " + string.Concat(Enumerable.Repeat("this sentence is long. ", 60));
        await gm.DeliverAsync(account, "first", "hello one");
        await gm.DeliverAsync(account, "second", longText, "Sender Two <second@example.com>");
        await gm.DeliverAsync(account, "third", "hello three", files: ("note.bin", [1, 2, 3]));
        var inbox = (await RoleAsync(server, "inbox")).Id;

        var all = await server.HeadersAsync(inbox, 0, 100, Ct);
        Assert.Equal(["first", "second", "third"], all.Select(h => h.Subject));
        Assert.Equal(all.Select(h => h.Uid).Order(), all.Select(h => h.Uid));
        Assert.All(all, h => Assert.Equal(inbox, h.FolderId));
        Assert.All(all, h => Assert.False(h.Seen));
        Assert.Contains("sender@example.com", all[0].From);
        Assert.Contains("Sender Name", all[0].From);
        Assert.False(all[0].HasAttachments);
        Assert.True(all[2].HasAttachments);
        Assert.True(all[0].Size > 0);
        Assert.True(all[0].Date > DateTimeOffset.UtcNow.AddHours(-1));
        // the snippet: the start of the text, one line, at most 200 characters
        Assert.StartsWith("hello one", all[0].Snippet);
        Assert.InRange(all[1].Snippet.Length, 20, 200);
        Assert.StartsWith("Dear reader, this sentence", all[1].Snippet);
        Assert.DoesNotContain('\n', all[1].Snippet);
        Assert.All(all, h => Assert.StartsWith("x", h.GmailId));          // GreenMail gives no lasting ids: they are made from the head
        Assert.Equal(all.Count, all.Select(h => h.GmailId).Distinct().Count());

        var after = await server.HeadersAsync(inbox, all[0].Uid, 100, Ct);
        Assert.Equal(["second", "third"], after.Select(h => h.Subject));
        Assert.Empty(await server.HeadersAsync(inbox, all[2].Uid, 100, Ct));
        var one = await server.HeadersAsync(inbox, 0, 1, Ct);
        Assert.Equal(["first"], one.Select(h => h.Subject));
        // the arrival at the server comes with the head, and can be asked for alone (what the sync does for rows that have none yet)
        Assert.All(all, h => Assert.True(h.Arrived > DateTimeOffset.UtcNow.AddHours(-1)));
        var arrivals = await server.ArrivalsAsync(inbox, [.. all.Select(h => h.Uid), 999_999u], Ct);
        Assert.Equal(all.Select(h => (h.Uid, h.Arrived!.Value)), arrivals.OrderBy(x => x.Key).Select(x => (x.Key, x.Value)));
    }

    [Fact]
    public async Task A_body_read_without_marking_seen_leaves_the_mail_unread_and_marking_seen_reads_it()
    {
        var (account, server) = await PersonAsync();
        await using var _ = server;
        await gm.DeliverAsync(account, "with file", "the text of the mail", files: ("data.bin", [10, 20, 30, 40]));
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var uid = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single().Uid;

        var body = await server.BodyAsync(inbox, uid, markSeen: false, Ct);
        Assert.Contains("the text of the mail", body.Text);
        Assert.Equal("with file", body.Header.Subject);
        Assert.False(body.Header.Seen);
        Assert.Equal([account.Address], body.To);
        var file = Assert.Single(body.Attachments);
        Assert.Equal("data.bin", file.Name);
        await using (var data = await server.AttachmentAsync(inbox, uid, file.PartId, Ct))
        {
            using var copy = new MemoryStream();
            await data.CopyToAsync(copy);
            Assert.Equal([10, 20, 30, 40], copy.ToArray());
        }
        Assert.False((await server.HeadersAsync(inbox, 0, 10, Ct)).Single().Seen);
        Assert.Equal(1, (await RoleAsync(server, "inbox")).Unread);

        var read = await server.BodyAsync(inbox, uid, markSeen: true, Ct);
        Assert.True(read.Header.Seen);
        Assert.True((await server.HeadersAsync(inbox, 0, 10, Ct)).Single().Seen);
        Assert.Equal(0, (await RoleAsync(server, "inbox")).Unread);
    }

    [Fact]
    public async Task A_folder_with_new_numbers_shows_another_validity_so_a_remembered_uid_is_known_to_be_stale()
    {
        gm.RequireDocker();
        var account = gm.NextAccount();
        await gm.RemakeFolderAsync(account, "Receipts", "first", "second");
        MailFolder before;
        uint remembered;
        await using (var server = await gm.OpenAsync(account))
        {
            before = (await server.FoldersAsync(Ct)).Single(f => f.Id == "Receipts");
            Assert.True(before.Validity > 0);
            Assert.Equal(before.Validity, (await server.FoldersAsync(Ct)).Single(f => f.Id == "Receipts").Validity);      // the same as long as the numbers hold
            remembered = (await server.HeadersAsync("Receipts", 0, 10, Ct)).Single(h => h.Subject == "first").Uid;
        }
        await Task.Delay(1500, Ct);          // the server makes the validity from its clock
        await gm.RemakeFolderAsync(account, "Receipts", "second", "first");
        await using (var server = await gm.OpenAsync(account))
        {
            Assert.Equal("second", (await server.HeadersAsync("Receipts", 0, 10, Ct)).Single(h => h.Uid == remembered).Subject);          // the danger: the number names another mail now
            Assert.NotEqual(before.Validity, (await server.FoldersAsync(Ct)).Single(f => f.Id == "Receipts").Validity);
        }
    }

    [Fact]
    public async Task Move_takes_exactly_the_listed_mails_to_the_target_folder()
    {
        var (account, server) = await PersonAsync("Trash");
        await using var _ = server;
        foreach (var s in new[] { "a", "b", "c" }) await gm.DeliverAsync(account, s, "text " + s);
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var mails = await server.HeadersAsync(inbox, 0, 10, Ct);

        await server.MoveAsync(inbox, [mails[0].Uid, mails[2].Uid], "Trash", Ct);

        Assert.Equal(["b"], (await server.HeadersAsync(inbox, 0, 10, Ct)).Select(h => h.Subject));
        Assert.Equal(["a", "c"], (await server.HeadersAsync("Trash", 0, 10, Ct)).Select(h => h.Subject).Order());
    }

    [Fact]
    public async Task Flags_set_and_clear_seen_and_starred_and_leave_the_other_alone()
    {
        var (account, server) = await PersonAsync();
        await using var _ = server;
        await gm.DeliverAsync(account, "flag me", "text");
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var uid = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single().Uid;

        await server.SetFlagsAsync(inbox, [uid], seen: true, starred: null, Ct);
        var h = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single();
        Assert.True(h.Seen);
        Assert.False(h.Starred);

        await server.SetFlagsAsync(inbox, [uid], seen: null, starred: true, Ct);
        h = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single();
        Assert.True(h.Seen);
        Assert.True(h.Starred);

        await server.SetFlagsAsync(inbox, [uid], seen: false, starred: false, Ct);
        h = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single();
        Assert.False(h.Seen);
        Assert.False(h.Starred);
    }

    [Fact]
    public async Task A_draft_is_saved_in_the_drafts_folder_and_can_be_read_back()
    {
        var (account, server) = await PersonAsync();   // no drafts folder yet: the server makes one
        await using var _ = server;
        var uid = await server.SaveDraftAsync(new OutgoingMail(["to@example.com"], ["cc@example.com"], ["bcc@example.com"], "my draft", "draft text", null,
            [new OutgoingFile("list.txt", "text/plain", Encoding.UTF8.GetBytes("1, 2, 3"))]), Ct);

        var drafts = await RoleAsync(server, "drafts");
        var body = await server.BodyAsync(drafts.Id, uid, markSeen: false, Ct);
        Assert.Equal("my draft", body.Header.Subject);
        Assert.Contains("draft text", body.Text);
        Assert.Equal(["to@example.com"], body.To);
        Assert.Equal(["cc@example.com"], body.Cc);
        Assert.Contains(account.Address, body.Header.From);
        Assert.Equal("list.txt", Assert.Single(body.Attachments).Name);
        Assert.Empty(await server.HeadersAsync((await RoleAsync(server, "inbox")).Id, 0, 10, Ct));
    }

    [Fact]
    public async Task A_sent_mail_reaches_the_recipient_with_its_reply_header()
    {
        gm.RequireDocker();
        var sender = gm.NextAccount();
        var receiver = gm.NextAccount();
        await using var sending = await gm.OpenAsync(sender);
        await using var receiving = await gm.OpenAsync(receiver);

        await sending.SendAsync(new OutgoingMail([receiver.Address], [], [], "hello there", "sent by the test", "<earlier@example.com>", []), Ct);

        var inbox = (await RoleAsync(receiving, "inbox")).Id;
        var mails = await receiving.HeadersAsync(inbox, 0, 10, Ct);
        var mail = Assert.Single(mails);
        Assert.Equal("hello there", mail.Subject);
        Assert.Contains(sender.Address, mail.From);
        var body = await receiving.BodyAsync(inbox, mail.Uid, markSeen: false, Ct);
        Assert.Contains("sent by the test", body.Text);
    }

    [Fact]
    public async Task Search_without_gmail_finds_by_subject_and_by_text_and_skips_the_trash()
    {
        var (account, server) = await PersonAsync("Trash");
        await using var _ = server;
        await gm.DeliverAsync(account, "invoice for the garden", "nothing special");
        await gm.DeliverAsync(account, "weekly note", "the invoice is attached later");
        await gm.DeliverAsync(account, "unrelated", "other words");
        await gm.DeliverAsync(account, "invoice in the bin", "other words");
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var bin = (await server.HeadersAsync(inbox, 0, 10, Ct)).Single(h => h.Subject == "invoice in the bin");
        await server.MoveAsync(inbox, [bin.Uid], "Trash", Ct);

        var found = await server.SearchAsync("invoice", 10, Ct);
        Assert.Equal(["invoice for the garden", "weekly note"], found.Select(h => h.Subject).Order());
        Assert.Single(await server.SearchAsync("invoice", 1, Ct));
        Assert.Empty(await server.SearchAsync("nonexistentword", 10, Ct));
        // the days are part of the server's search
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.Equal(2, (await server.SearchAsync("invoice", 10, Ct, new SearchDays(today.AddDays(-1), today.AddDays(1)))).Count);
        Assert.Empty(await server.SearchAsync("invoice", 10, Ct, new SearchDays(null, new DateOnly(2000, 1, 1))));
        Assert.Empty(await server.SearchAsync("invoice", 10, Ct, new SearchDays(today.AddDays(5), null)));
    }

    [Fact]
    public async Task The_certificate_is_checked_when_no_test_option_is_given()
    {
        gm.RequireDocker();
        var account = gm.NextAccount();
        var e = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(account, GreenMailFixture.Password, new MailServerOptions(null, GreenMailFixture.OutboundRules), Ct));
        Assert.Equal("mail.tls_failed", e.Code);
    }

    [Fact]
    public async Task A_wrong_password_and_an_unreachable_server_give_their_own_clear_codes()
    {
        gm.RequireDocker();
        var account = gm.NextAccount();
        var wrong = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(account, "not-the-password", GreenMailFixture.Options, Ct));
        Assert.Equal("mail.auth_failed", wrong.Code);
        Assert.DoesNotContain("not-the-password", wrong.ToString());

        var nowhere = account with { ImapPort = 1 };
        var down = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(nowhere, GreenMailFixture.Password, GreenMailFixture.Options, Ct));
        Assert.Equal("mail.unreachable", down.Code);
    }

    // ---- sending (DECISIONS 38) ----

    [Fact]
    public async Task A_sent_mail_is_found_by_its_Message_ID()
    {
        var (account, server) = await PersonAsync("Sent");
        await using var _ = server;
        var id = Guid.NewGuid().ToString("N") + "@outbox.invalid";
        await server.SendAsync(new OutgoingMail([account.Address], [], [], "to myself", "text", null, [], id), Ct);
        await using (var before = await gm.OpenAsync(account)) Assert.False(await before.WasSentAsync(id, Ct));
        // GreenMail is no Gmail and files nothing by itself: the mail is moved to Sent as a server with that habit would have it
        var inbox = (await RoleAsync(server, "inbox")).Id;
        var mail = Assert.Single(await server.HeadersAsync(inbox, 0, 10, Ct));
        await server.MoveAsync(inbox, [mail.Uid], "Sent", Ct);
        await using var after = await gm.OpenAsync(account);
        Assert.True(await after.WasSentAsync(id, Ct));
        Assert.False(await after.WasSentAsync("never-" + id, Ct));
    }

    [Fact]
    public async Task A_recipient_the_server_refuses_is_a_final_fault()
    {
        var (_, server) = await PersonAsync();
        await using var _s = server;
        // GreenMail takes nearly every address, but not one with ">" outside quotes: it answers 501 at RCPT, a real refusal of the recipient
        var refused = await Assert.ThrowsAsync<MailSendException>(() => server.SendAsync(new OutgoingMail(["a@[>]"], [], [], "s", "t", null, []), Ct));
        Assert.Equal((SendFault.Final, SendReason.Address), (refused.Fault, refused.Reason));
    }

}
