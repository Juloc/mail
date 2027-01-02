using Mail.Data.Mailbox;
using MailKit;
using Npgsql;
using Base.Data;
using Mail.Sync;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Tests.Inbox;

/// <summary>The sync starts at the newest mail and goes back; a folder that fails does not stop the others; a canceled connect does not stop the worker. Made-up mail only (SEC-06).</summary>
public sealed partial class InboxTests
{
    private static void Fill(FakeMailServer server, string folder, int count)
    {
        for (var i = 1; i <= count; i++) server.Add(folder, "Ben <ben@example.com>", "Mail " + i, "text");
    }

    private static async Task<(long Low, long High, bool Complete, int Rows)> StateAsync(AppKit kit, Guid owner, string folder)
    {
        var s = (await RowsAsync(kit, "select low_uid, last_uid, complete from mail_sync where owner_id = $1 and folder_id = $2", r => (r.IsDBNull(0) ? 0L : r.GetInt64(0), r.GetInt64(1), r.GetBoolean(2)), owner, folder))[0];
        var n = (await RowsAsync(kit, "select count(*)::int from mail_header where owner_id = $1 and folder_id = $2", r => r.GetInt32(0), owner, folder))[0];
        return (s.Item1, s.Item2, s.Item3, n);
    }

    [Fact]
    public async Task A_mail_whose_first_words_end_in_half_an_emoji_does_not_stop_its_folder()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Emoji", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        server.Add("INBOX", "Ben <ben@example.com>", "before", "text");
        server.Add("INBOX", "Shop \uD83C <shop@example.com>", "Sale \uDF89 now\0", new string('a', 199) + "\U0001F389 and more");          // the cut at 200 goes through the emoji
        server.Add("INBOX", "Ben <ben@example.com>", "after", "text");

        await RoundAsync(kit, boxes, a.Id);

        Assert.Equal(3, (await StateAsync(kit, a.Id, "INBOX")).Rows);
    }

    [Theory]
    [InlineData("plain", 200, "plain")]
    [InlineData("ab\U0001F389cd", 3, "ab")]
    [InlineData("ab\U0001F389cd", 4, "ab\U0001F389")]
    [InlineData("a\0b", 200, "ab")]
    [InlineData(null, 200, "")]
    [InlineData("\U0001F389", 0, "")]
    public void Text_from_a_mail_can_always_be_written(string? text, int max, string written) => Assert.Equal(written, WellFormed.Of(text, max));

    // half an emoji cannot stand in an attribute: the compiler writes those as UTF-8
    [Fact]
    public void Half_an_emoji_inside_becomes_the_replacement_character()
    {
        Assert.Equal("a\uFFFDb", WellFormed.Of("a" + '\uD83C' + "b"));
        Assert.Equal("a\uFFFD", WellFormed.Of("a" + '\uDF89'));
    }

    [Fact]
    public async Task A_fresh_folder_takes_its_newest_mails_first_and_then_goes_back_until_complete()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 1200);

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((701L, 1200L, false, 500), await StateAsync(kit, a.Id, "INBOX"));

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((201L, 1200L, false, 1000), await StateAsync(kit, a.Id, "INBOX"));

        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((1L, 1200L, true, 1200), await StateAsync(kit, a.Id, "INBOX"));

        var again = await RoundAsync(kit, boxes, a.Id);                                            // complete: backfill has stopped
        Assert.Equal(0, again.Added);
        Assert.Equal(1200, (await StateAsync(kit, a.Id, "INBOX")).Rows);
    }

    [Fact]
    public async Task A_folder_with_new_numbers_is_forgotten_and_read_again()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 4);
        Fill(server, "Familie", 2);
        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal("Mail 1", (await RowsAsync(kit, "select subject from mail_header where owner_id = $1 and folder_id = 'INBOX' and uid = 1", r => r.GetString(0), a.Id))[0]);

        server.Renumber("INBOX");
        await RoundAsync(kit, boxes, a.Id);
        var rows = await RowsAsync(kit, "select uid, gmail_id from mail_header where owner_id = $1 and folder_id = 'INBOX' order by uid", r => (Uid: (uint)r.GetInt64(0), GmailId: r.GetString(1)), a.Id);
        Assert.Equal(server.Mails.Where(m => m.FolderId == "INBOX").OrderBy(m => m.Uid).Select(m => (m.Uid, m.GmailId)), rows);          // each number names the mail the server has under it
        Assert.Equal((1L, 4L, true, 4), await StateAsync(kit, a.Id, "INBOX"));
        Assert.Equal(2, (await StateAsync(kit, a.Id, "Familie")).Rows);                            // the other folders stay
    }

    [Fact]
    public async Task New_mail_during_the_backfill_is_fetched_first()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 1200);
        await RoundAsync(kit, boxes, a.Id);

        Fill(server, "INBOX", 3);
        var round = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(503, round.Added);                                                            // the three new ones and one batch back
        var state = await StateAsync(kit, a.Id, "INBOX");
        Assert.Equal(1203L, state.High);
        Assert.Equal(201L, state.Low);
        Assert.Equal(1003, state.Rows);
    }

    [Fact]
    public async Task A_folder_that_fails_does_not_stop_the_others()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "Familie", 2);
        Fill(server, "INBOX", 3);
        server.FailingFolders.Add("Familie");

        var round = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(1, round.Failed);
        Assert.Equal(3, (await StateAsync(kit, a.Id, "INBOX")).Rows);
        Assert.Equal(0, (await StateAsync(kit, a.Id, "Familie")).Rows);

        server.FailingFolders.Clear();
        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(2, (await StateAsync(kit, a.Id, "Familie")).Rows);
    }

    [Fact]
    public async Task A_connection_that_dies_in_one_folder_is_reopened_so_the_next_folder_is_still_synced()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 3);
        Fill(server, "Familie", 2);
        server.ConnectionKillers.Add("INBOX");                                                     // the inbox goes first and kills the connection

        await using var open = (await boxes.OpenAsync(a.Id, Accounts[a.Id], default))!;
        var round = await kit.App.Services.GetRequiredService<SyncRound>().RunAsync(a.Id, Accounts[a.Id], open, default, _ => { server.Reconnect(); return boxes.OpenAsync(a.Id, Accounts[a.Id], default); });

        Assert.Equal(1, round.Failed);                                                             // only the inbox failed
        Assert.Equal(1, server.Reconnects);
        Assert.Equal(2, (await StateAsync(kit, a.Id, "Familie")).Rows);
    }

    [Fact]
    public async Task A_connection_that_cannot_be_reopened_ends_the_round_for_the_account()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "INBOX", 3);
        Fill(server, "Familie", 2);
        Fill(server, "Zweig", 2);
        server.Folders.Add(new("Zweig", "Zweig", "label", 0));
        server.ConnectionKillers.Add("INBOX");

        await using var open = (await boxes.OpenAsync(a.Id, Accounts[a.Id], default))!;
        var tries = 0;
        var round = await kit.App.Services.GetRequiredService<SyncRound>().RunAsync(a.Id, Accounts[a.Id], open, default, _ => { tries++; throw new MailServerException("mail.unreachable", "gone"); });

        Assert.Equal(1, tries);                                                                    // one try, then the round stops
        Assert.Equal(1, round.Failed);
        Assert.Equal(0, server.HeaderRequests.GetValueOrDefault("Familie"));
    }

    [Fact]
    public async Task A_folder_the_server_refuses_is_skipped_in_the_next_round_and_retried_after_the_back_off()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        Fill(server, "Familie", 2);
        Fill(server, "INBOX", 1);
        server.RefusedFolders.Add("Familie");

        var first = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal((1, 0), (first.Failed, first.Skipped));
        var asked = server.HeaderRequests["Familie"];

        var second = await RoundAsync(kit, boxes, a.Id);                                           // within the hour: not asked
        Assert.Equal((0, 1), (second.Failed, second.Skipped));
        Assert.Equal(asked, server.HeaderRequests["Familie"]);
        Assert.Equal(1, (await RowsAsync(kit, "select refusals from mail_sync where owner_id = $1 and folder_id = 'Familie'", r => r.GetInt32(0), a.Id))[0]);

        await AgeRefusalAsync(kit, a.Id, TimeSpan.FromMinutes(61));
        var third = await RoundAsync(kit, boxes, a.Id);                                            // back-off over: asked again, refused again, now waits 2 h
        Assert.Equal((1, 0), (third.Failed, third.Skipped));
        Assert.Equal(asked + 1, server.HeaderRequests["Familie"]);
        Assert.Equal(2, (await RowsAsync(kit, "select refusals from mail_sync where owner_id = $1 and folder_id = 'Familie'", r => r.GetInt32(0), a.Id))[0]);
        await AgeRefusalAsync(kit, a.Id, TimeSpan.FromMinutes(61));
        Assert.Equal(1, (await RoundAsync(kit, boxes, a.Id)).Skipped);

        await AgeRefusalAsync(kit, a.Id, TimeSpan.FromHours(3));
        server.RefusedFolders.Clear();                                                             // a good round clears the memory
        Assert.Equal(0, (await RoundAsync(kit, boxes, a.Id)).Failed);
        Assert.Equal((0, 2), (await RowsAsync(kit, "select refusals, (select count(*)::int from mail_header h where h.owner_id = s.owner_id and h.folder_id = s.folder_id) from mail_sync s where owner_id = $1 and folder_id = 'Familie'", r => (r.GetInt32(0), r.GetInt32(1)), a.Id))[0]);
    }

    private static Task AgeRefusalAsync(AppKit kit, Guid owner, TimeSpan by) =>
        kit.App.Services.GetRequiredService<NpgsqlDataSource>().ExecAsync("update mail_sync set refused_at = refused_at - make_interval(secs => $2) where owner_id = $1 and refused_at is not null", default, owner, by.TotalSeconds);

    [Fact]
    public void The_back_off_starts_at_one_hour_doubles_and_stops_at_one_day()
    {
        Assert.Equal([1d, 2, 4, 8, 16, 24, 24], new[] { 1, 2, 3, 4, 5, 6, 9 }.Select(n => SyncRound.Backoff(n).TotalHours));
    }

    [Fact]
    public void A_folder_that_does_not_exist_or_cannot_be_selected_gets_no_role()
    {
        var roles = MailKitServer.RolesOf([
            ("INBOX", "INBOX", FolderAttributes.HasChildren), ("Real", "Real", FolderAttributes.HasNoChildren),
            ("Ghost", "Ghost", FolderAttributes.NonExistent | FolderAttributes.HasNoChildren), ("[Gmail]", "[Gmail]", FolderAttributes.NoSelect | FolderAttributes.HasChildren),
            ("[Gmail]/Sent Mail", "Sent Mail", FolderAttributes.Sent)]);
        Assert.Equal("inbox", roles["INBOX"]);
        Assert.Equal("label", roles["Real"]);
        Assert.Equal("sent", roles["[Gmail]/Sent Mail"]);
        Assert.False(roles.ContainsKey("Ghost"));
        Assert.False(roles.ContainsKey("[Gmail]"));
    }

    [Fact]
    public void Spam_important_and_the_gmail_container_are_never_labels()
    {
        var roles = MailKitServer.RolesOf([
            ("INBOX", "INBOX", FolderAttributes.HasNoChildren), ("[Gmail]", "[Gmail]", FolderAttributes.HasChildren),
            ("[Gmail]/Spam", "Spam", FolderAttributes.Junk), ("[Gmail]/Wichtig", "Wichtig", FolderAttributes.Important),
            ("Spam", "Spam", FolderAttributes.HasNoChildren), ("09 Angebote", "09 Angebote", FolderAttributes.HasNoChildren)]);
        Assert.False(roles.ContainsKey("[Gmail]"));                 // selectable or not, the container is no label
        Assert.Equal("junk", roles["[Gmail]/Spam"]);
        Assert.Equal("important", roles["[Gmail]/Wichtig"]);
        Assert.Equal("label", roles["Spam"]);                       // the junk role is taken by the attribute: a person's own folder of that name stays a label
        Assert.Equal("label", roles["09 Angebote"]);
        Assert.Equal(["09 Angebote", "Spam"], roles.Where(r => r.Value == "label").Select(r => r.Key).Order().ToArray());
    }

    [Fact]
    public void The_cause_of_a_failure_names_the_code_and_kinds_but_no_message()
    {
        var e = new MailServerException("mail.failed", "The mail server answered with an error.", new InvalidOperationException("secret words of the server"));
        var cause = SyncFailure.Cause(new SyncFailure("backfill", e));
        Assert.Contains("mail.failed", cause);
        Assert.Contains("InvalidOperationException", cause);
        Assert.DoesNotContain("secret", cause);
        Assert.StartsWith("canceled", SyncFailure.Cause(new OperationCanceledException("secret")));
    }

    private sealed class CancelingFactory(Guid badAccount, IMailServerFactory inner) : IMailServerFactory
    {
        public Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct) =>
            accountId == badAccount ? throw new OperationCanceledException("the limit of the connect") : inner.OpenAsync(ownerId, accountId, ct);

        public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => inner.ConnectedAccountsAsync(ct);
    }

    [Fact]
    public async Task A_canceled_connect_fails_the_account_but_neither_the_worker_nor_the_other_accounts()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var bad = await kit.AddAccountAsync(a.Id, "bad@example.com", "Bad");
        boxes.Connect(a.Id, bad.Id);
        var good = await kit.AddAccountAsync(a.Id, "good@example.com", "Good");
        Fill(boxes.Connect(a.Id, good.Id), "INBOX", 2);
        var services = new ServiceCollection().AddSingleton<IMailServerFactory>(new CancelingFactory(bad.Id, boxes)).BuildServiceProvider();
        var worker = new SyncWorker(services, kit.App.Services.GetRequiredService<SyncRound>(), NullLogger<SyncWorker>.Instance);

        Assert.Equal(1, await worker.RunOnceAsync(CancellationToken.None));                       // the good account was synced

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunOnceAsync(stopping.Token));      // a real stop still stops
    }
}
