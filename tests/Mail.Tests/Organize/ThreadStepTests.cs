using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Tests.Reading;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Organize;

/// <summary>A step on the row of a conversation takes all its mails and its "Rückgängig" brings all of them back; one mail of an opened conversation can go to the trash alone.</summary>
public sealed class ThreadStepTests
{
    private const string Inbox = "INBOX", Trash = "[Gmail]/Trash", Ben = "Ben Muster <ben@example.com>";
    private static readonly DateTimeOffset Day = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(ReadingKit Kit, Reader Who, MailHeader[] Mails)> StartAsync(int count = 4)
    {
        var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Acts");
        var mails = Enumerable.Range(0, count).Select(i => a.Server.InThread("th", Inbox, Ben, "Plan", "mail " + i, seen: true, date: Day.AddHours(i))).ToArray();
        await kit.SyncAsync(a);
        return (kit, a, mails);
    }

    private static async Task<string> RowAsync(ReadingKit kit, Reader who, MailHeader mail) =>
        (await kit.Kit.App.Services.GetRequiredService<NpgsqlDataSource>().QueryAsync("select row_id from mail_header where owner_id = $1 and gmail_id = $2 and folder_id = $3",
            static r => r.GetGuid(0), default, who.Id, mail.GmailId, Inbox)).Single().ToString("D");

    private static Task<HttpResponseMessage> ArchiveRowAsync(ReadingKit kit, Reader who, string row) =>
        kit.PostAsync(who, "/mail/act", [new("do", "archive"), new("threads", "1"), new("m", row), new("next", "/")]);

    private static string Cookie(HttpResponseMessage answer) => Uri.UnescapeDataString(string.Join('\n', answer.Headers.TryGetValues("Set-Cookie", out var set) ? set : []));

    private static async Task<HttpResponseMessage> UndoAsync(ReadingKit kit, Reader who, HttpResponseMessage answer)
    {
        var address = Regex.Match(Uri.UnescapeDataString(string.Join('\n', answer.Headers.GetValues("Set-Cookie"))), @"/mail/undo\?u=[^|;]+").Value;
        Assert.NotEmpty(address);
        return await kit.PostAsync(who, address, []);
    }

    private static string[] In(FakeMailServer server, string folder) => [.. server.Mails.Where(m => m.FolderId == folder).Select(m => m.GmailId).Order(StringComparer.Ordinal)];

    private static string[] Ids(IEnumerable<MailHeader> mails) => [.. mails.Select(m => m.GmailId).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task The_row_says_how_many_and_archiving_it_takes_all_and_Undo_brings_all_back()
    {
        var (kit, a, mails) = await StartAsync();
        await using var _ = kit;
        var list = await kit.PageAsync(a, "/");
        Assert.Contains("Ben Muster · 4", list);
        Assert.Contains("name=\"threads\" value=\"1\"", list);

        var answer = await ArchiveRowAsync(kit, a, await RowAsync(kit, a, mails[3]));

        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        Assert.Contains("hint.org.archive|n=4|/mail/undo?u=", Cookie(answer));
        Assert.Empty(In(a.Server, Inbox));
        await UndoAsync(kit, a, answer);
        Assert.Equal(Ids(mails), In(a.Server, Inbox));
        Assert.Contains("Ben Muster · 4", await kit.PageAsync(a, "/"));
    }

    [Fact]
    public async Task A_mail_the_server_refuses_is_said_and_Undo_brings_back_exactly_the_done_ones()
    {
        var (kit, a, mails) = await StartAsync();
        await using var _ = kit;
        a.Server.RefusedMails.Add(mails[1].GmailId);

        var answer = await ArchiveRowAsync(kit, a, await RowAsync(kit, a, mails[3]));

        Assert.Contains("hint.org.partly|n=3|/mail/undo?u=", Cookie(answer));
        Assert.Equal([mails[1].GmailId], In(a.Server, Inbox));
        a.Server.RefusedMails.Clear();
        await UndoAsync(kit, a, answer);
        Assert.Equal(Ids(mails), In(a.Server, Inbox));
        Assert.Equal(4, (await kit.CacheAsync(a)).Select(m => m.Id).Distinct().Count());
    }

    [Fact]
    public async Task A_mail_that_arrived_after_the_page_was_loaded_stays()
    {
        var (kit, a, mails) = await StartAsync();
        await using var _ = kit;
        var row = await RowAsync(kit, a, mails[3]);
        var late = a.Server.InThread("th", Inbox, Ben, "Re: Plan", "late", date: Day.AddDays(1));
        await kit.SyncAsync(a);

        var answer = await ArchiveRowAsync(kit, a, row);

        Assert.Contains("hint.org.archive|n=4", Cookie(answer));
        Assert.Equal([late.GmailId], In(a.Server, Inbox));
    }

    [Fact]
    public async Task More_than_a_hundred_mails_of_a_row_are_taken_back_by_one_short_link()
    {
        var (kit, a, mails) = await StartAsync(250);
        await using var _ = kit;

        var answer = await ArchiveRowAsync(kit, a, await RowAsync(kit, a, mails[^1]));

        Assert.Contains("hint.org.archive|n=250", Cookie(answer));
        Assert.Single(Regex.Match(Cookie(answer), @"/mail/undo\?u=([^&|]+)").Groups[1].Value.Split(','));
        await UndoAsync(kit, a, answer);
        Assert.Equal(Ids(mails), In(a.Server, Inbox));
    }

    [Fact]
    public async Task One_mail_of_a_conversation_goes_to_the_trash_alone_and_Undo_takes_it_back()
    {
        var (kit, a, mails) = await StartAsync(3);
        await using var _ = kit;
        var page = ReadingKit.Address(a, mails[2].GmailId) + "?from=%2F";
        var other = ReadingKit.Address(a, mails[1].GmailId) + "?from=%2F";
        var html = await kit.PageAsync(a, page);
        Assert.Contains("Nur diese Mail in den Papierkorb", html);
        Assert.Contains("name=\"stay\" value=\"1\"", html);

        var answer = await kit.PostAsync(a, "/mail/act", [new("account", a.Account.ToString("D")), new("id", mails[2].GmailId), new("do", "trash"), new("next", "/"), new("page", other), new("stay", "1")]);

        Assert.Equal(other, answer.Headers.Location!.OriginalString);
        Assert.Contains("hint.org.trash_one|n=1", Cookie(answer));
        Assert.Equal(Ids(mails[..2]), In(a.Server, Inbox));
        Assert.Equal([mails[2].GmailId], In(a.Server, Trash));
        Assert.DoesNotContain("mail 2", await kit.PageAsync(a, other));
        var back = await UndoAsync(kit, a, answer);
        Assert.Equal(other, back.Headers.Location!.OriginalString);
        Assert.Equal(Ids(mails), In(a.Server, Inbox));
    }

    [Fact]
    public async Task A_single_mail_has_no_such_menu()
    {
        var (kit, a, mails) = await StartAsync(1);
        await using var _ = kit;

        Assert.DoesNotContain("Nur diese Mail", await kit.PageAsync(a, ReadingKit.Address(a, mails[0].GmailId)));
    }
}
