using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Sync;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Inbox;

/// <summary>Slice D: the sync round, the cache and the lists of mail, with a mailbox of its own per person (<see cref="PerPersonMailboxes"/>). Made-up mail only (SEC-06).</summary>
public sealed partial class InboxTests
{
    [GeneratedRegex("<tr class=\"t-row\"")]
    private static partial Regex Senders();          // one a mail of the list

    [GeneratedRegex("href=\"([^\"]+)\"[^>]*rel=\"next\"|rel=\"next\"[^>]*href=\"([^\"]+)\"")]
    private static partial Regex Next();

    private static async Task<(AppKit Kit, PerPersonMailboxes Boxes)> StartAsync()
    {
        var boxes = new PerPersonMailboxes();
        var kit = await AppKit.StartAsync(background: false, services: s => s.AddSingleton<IMailServerFactory>(boxes));
        return (kit, boxes);
    }

    /// <summary>Connects a made-up account of the person (a row in the database) and gives it a mailbox of its own.</summary>
    private static async Task<FakeMailServer> ConnectAsync(AppKit kit, PerPersonMailboxes boxes, Guid owner, string address = "me@example.com", string name = "Privat")
    {
        var account = await kit.AddAccountAsync(owner, address, name);
        Accounts[owner] = account.Id;
        return boxes.Connect(owner, account.Id);
    }

    private static readonly Dictionary<Guid, Guid> Accounts = [];

    /// <summary>One round for the person's (first connected) account.</summary>
    private static Task<SyncResult> RoundAsync(AppKit kit, PerPersonMailboxes boxes, Guid owner) => RoundAsync(kit, boxes, owner, Accounts[owner]);

    private static async Task<SyncResult> RoundAsync(AppKit kit, PerPersonMailboxes boxes, Guid owner, Guid account)
    {
        await using var server = (await boxes.OpenAsync(owner, account, default))!;
        return await kit.App.Services.GetRequiredService<SyncRound>().RunAsync(owner, account, server, default);
    }

    private static Task<List<T>> RowsAsync<T>(AppKit kit, string sql, Func<NpgsqlDataReader, T> map, params object?[] args) =>
        kit.App.Services.GetRequiredService<NpgsqlDataSource>().QueryAsync(sql, map, default, args);

    private static async Task<string> PageAsync(AppKit kit, string url, string token)
    {
        var response = await kit.Client.SendAsync(kit.Get(url, token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task A_round_adds_new_mails_and_updates_flags()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        server.Add("INBOX", "Ben <ben@example.com>", "First", "one");
        server.Add("INBOX", "Cleo <cleo@example.com>", "Second", "two");

        var first = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(2, first.Added);
        Assert.Equal(2, (await RowsAsync(kit, "select count(*)::int from mail_header where owner_id = $1", r => r.GetInt32(0), a.Id))[0]);

        await server.SetFlagsAsync("INBOX", [1], seen: true, starred: true, default);
        var second = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(0, second.Added);
        Assert.Equal(1, second.Refreshed);
        var row = (await RowsAsync(kit, "select seen, starred from mail_header where owner_id = $1 and uid = 1", r => (r.GetBoolean(0), r.GetBoolean(1)), a.Id))[0];
        Assert.Equal((true, true), row);
    }

    [Fact]
    public async Task A_second_round_fetches_only_newer_uids()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        for (var i = 1; i <= 3; i++) server.Add("INBOX", "Ben <ben@example.com>", "Mail " + i, "text");
        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(3, (await RowsAsync(kit, "select last_uid from mail_sync where owner_id = $1 and folder_id = 'INBOX'", r => r.GetInt64(0), a.Id))[0]);

        server.Add("INBOX", "Ben <ben@example.com>", "Mail 4", "text");
        server.Add("INBOX", "Ben <ben@example.com>", "Mail 5", "text");
        boxes.HeaderCalls.Clear();
        var second = await RoundAsync(kit, boxes, a.Id);

        Assert.Equal(2, second.Added);                                                         // only the two new ones were taken in
        Assert.Contains(boxes.HeaderCalls, c => c is { Folder: "INBOX", Since: 3 });           // the new-mail request began after the last UID
        Assert.DoesNotContain(boxes.HeaderCalls, c => c.Folder == "INBOX" && c.Since > 3);
        Assert.Equal(5, (await RowsAsync(kit, "select last_uid from mail_sync where owner_id = $1 and folder_id = 'INBOX'", r => r.GetInt64(0), a.Id))[0]);
        Assert.Equal(5, (await RowsAsync(kit, "select count(*)::int from mail_header where owner_id = $1", r => r.GetInt32(0), a.Id))[0]);
    }

    [Fact]
    public async Task A_mail_that_left_the_server_is_dropped_and_the_snippet_stays_short()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        server.Add("INBOX", "Ben <ben@example.com>", "Stays", "text");
        server.Add("INBOX", "Ben <ben@example.com>", "Goes", "text");
        server.Mails.Add(new MailHeader("INBOX", 3, "g9", "t9", "Ben <ben@example.com>", "Long", DateTimeOffset.UnixEpoch.AddDays(21000), new string('x', 500), false, false, false, 500));
        await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(200, (await RowsAsync(kit, "select max(length(snippet))::int from mail_header where owner_id = $1", r => r.GetInt32(0), a.Id))[0]);

        server.Mails.RemoveAll(m => m.Subject == "Goes");
        var round = await RoundAsync(kit, boxes, a.Id);
        Assert.Equal(1, round.Removed);
        Assert.Equal(["Stays", "Long"], (await RowsAsync(kit, "select subject from mail_header where owner_id = $1 order by uid", r => r.GetString(0), a.Id)));
    }

    [Fact]
    public async Task A_person_never_sees_the_mail_of_another_in_the_list_or_in_a_search()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var b = await kit.AddPersonAsync("Ben Test", "member");
        (await ConnectAsync(kit, boxes, a.Id)).Add("INBOX", "Ben <ben@example.com>", "Secret of Anna", "text");
        (await ConnectAsync(kit, boxes, b.Id, "ben@example.com")).Add("INBOX", "Cleo <cleo@example.com>", "Note of Ben", "text");
        await RoundAsync(kit, boxes, a.Id);
        await RoundAsync(kit, boxes, b.Id);

        var listB = await PageAsync(kit, "/", b.Token);
        Assert.Contains("Note of Ben", listB);
        Assert.DoesNotContain("Secret of Anna", listB);

        var searchB = await PageAsync(kit, "/?q=Secret", b.Token);
        Assert.DoesNotContain("Secret of Anna", searchB);
        Assert.Contains(boxes.Searches, s => s.Owner == b.Id && s.Query == "Secret");           // it was Ben's own mailbox that was asked
        Assert.DoesNotContain(boxes.Searches, s => s.Owner == a.Id);

        var listA = await PageAsync(kit, "/", a.Token);
        Assert.Contains("Secret of Anna", listA);
        Assert.DoesNotContain("Note of Ben", listA);
    }

    [Fact]
    public async Task A_search_goes_to_the_server_and_not_to_the_cache()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        server.Add("INBOX", "Ben <ben@example.com>", "Cached mail", "text");
        await RoundAsync(kit, boxes, a.Id);
        server.Add("INBOX", "Cleo <cleo@example.com>", "Newest harvest news", "text");     // on the server, not yet in the cache

        var search = await PageAsync(kit, "/?q=harvest", a.Token);
        Assert.Contains("Newest harvest news", search);
        Assert.Contains(boxes.Searches, s => s.Owner == a.Id && s.Query == "harvest");
        Assert.DoesNotContain("Newest harvest news", await PageAsync(kit, "/", a.Token));     // the plain list is the cache
    }

    [Fact]
    public async Task The_list_gives_50_mails_and_a_link_to_the_next_page()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var server = await ConnectAsync(kit, boxes, a.Id);
        for (var i = 1; i <= 60; i++) server.Add("INBOX", "Ben <ben@example.com>", "Paged mail " + i, "text");
        await RoundAsync(kit, boxes, a.Id);

        var first = await PageAsync(kit, "/", a.Token);
        Assert.Equal(50, Senders().Count(first));
        Assert.Contains("Paged mail 60", first);                  // newest first
        Assert.DoesNotContain("Paged mail 10<", first);
        var next = Next().Match(first);
        Assert.True(next.Success, "the first page has a link to the next one");
        var href = System.Net.WebUtility.HtmlDecode(next.Groups[1].Success ? next.Groups[1].Value : next.Groups[2].Value);

        var second = await PageAsync(kit, href, a.Token);
        Assert.Equal(10, Senders().Count(second));
        Assert.Contains("Paged mail 1<", second);
        Assert.DoesNotContain("rel=\"next\"", second);
    }

    [Fact]
    public async Task The_places_render_for_a_person_without_a_mailbox()
    {
        var (kit, _) = await StartAsync();
        await using var _kit = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        foreach (var url in new[] { "/", "/drafts", "/sent", "/starred", "/trash", "/accounts", "/mail/list?place=inbox" })
        {
            var html = await PageAsync(kit, url, a.Token);
            Assert.Equal(0, Senders().Count(html));
        }
        Assert.Contains("class=\"empty\"", await PageAsync(kit, "/", a.Token));
    }

    [Fact]
    public async Task Two_accounts_are_listed_together_with_a_badge_and_a_filter_and_deleting_one_removes_its_cache()
    {
        var (kit, boxes) = await StartAsync();
        await using var _k = kit;
        var a = await kit.AddPersonAsync("Anna Test", "member");
        var b = await kit.AddPersonAsync("Ben Test", "member");
        var home = await kit.AddAccountAsync(a.Id, "anna.home@example.com", "Privat");
        var work = await kit.AddAccountAsync(a.Id, "anna.work@example.com", "Arbeit");
        boxes.Connect(a.Id, home.Id).Add("INBOX", "Ben <ben@example.com>", "Home mail", "text");
        boxes.Connect(a.Id, work.Id).Add("INBOX", "Cleo <cleo@example.com>", "Work mail", "text");
        await RoundAsync(kit, boxes, a.Id, home.Id);
        await RoundAsync(kit, boxes, a.Id, work.Id);

        var all = await PageAsync(kit, "/", a.Token);
        Assert.Contains("Home mail", all);
        Assert.Contains("Work mail", all);
        Assert.Contains("class=\"badge cat-soft fit\"", all);                                         // the badge of the account
        Assert.Contains("name=\"account\"", all);                                            // and the filter of the accounts, only with several
        var onlyWork = await PageAsync(kit, "/?account=" + work.Id, a.Token);
        Assert.Contains("Work mail", onlyWork);
        Assert.DoesNotContain("Home mail", onlyWork);
        Assert.Contains("Arbeit", await PageAsync(kit, "/accounts", a.Token));

        // a second person sees none of it, even asking for the account by id
        Assert.DoesNotContain("Work mail", await PageAsync(kit, "/?account=" + work.Id, b.Token));
        Assert.DoesNotContain("Home mail", await PageAsync(kit, "/", b.Token));

        // searching asks every account's own server and merges
        var search = await PageAsync(kit, "/?q=mail", a.Token);
        Assert.Contains("Home mail", search);
        Assert.Contains("Work mail", search);
        Assert.Equal(2, boxes.Searches.Count(s => s.Owner == a.Id));

        var store = kit.App.Services.GetRequiredService<AccountStore>();
        Assert.True(await store.DeleteAsync(a.Id, work.Id, default));
        Assert.Equal(1, (await RowsAsync(kit, "select count(*)::int from mail_header where owner_id = $1", r => r.GetInt32(0), a.Id))[0]);
        Assert.Equal(0, (await RowsAsync(kit, "select count(*)::int from mail_header where account_id = $1", r => r.GetInt32(0), work.Id))[0]);
        Assert.Equal(0, (await RowsAsync(kit, "select count(*)::int from mail_sync where account_id = $1", r => r.GetInt32(0), work.Id))[0]);
        Assert.DoesNotContain("Work mail", await PageAsync(kit, "/", a.Token));
    }
}
