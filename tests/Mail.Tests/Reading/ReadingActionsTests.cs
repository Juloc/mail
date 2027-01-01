using System.Net;
using System.Text.RegularExpressions;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;

namespace Mail.Tests.Reading;

/// <summary>
/// The organizing actions of the reading page: they take the whole conversation shown, by the mails' ids, lead back to the list the person came from with the toast and its "Rückgängig", except star, which stays on the page. "Als ungelesen
/// markieren" leads to the list and the mails stay unread. The mailbox is the in-memory fake.
/// </summary>
public sealed partial class ReadingActionsTests
{
    private const string Inbox = "INBOX", Sent = "[Gmail]/Sent Mail", All = "[Gmail]/All Mail", Trash = "[Gmail]/Trash", Label = "Familie";
    private const string Ben = "Ben Muster <ben@example.com>";
    private const string Back = "/?filter=unread";
    private static readonly DateTimeOffset Day = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex("<input type=\"hidden\" name=\"(?<name>account|id|next|page)\" value=\"(?<value>[^\"]*)\"")]
    private static partial Regex Hidden();

    /// <summary>A conversation of an inbox mail, the person's own answer and an archived mail, opened from a filtered inbox.</summary>
    private static async Task<(ReadingKit Kit, Reader Who, MailHeader InInbox, MailHeader Own, MailHeader Archived)> StartAsync(bool deleteForever = false)
    {
        var kit = await ReadingKit.StartAsync(deleteForever: deleteForever);
        var a = await kit.PersonAsync("Anna Acts");
        var first = a.Server.InThread("th", Inbox, Ben, "Plan", "the question", date: Day);
        var own = a.Server.InThread("th", Sent, "me@example.com", "Re: Plan", "my answer", seen: true, date: Day.AddHours(1));
        var archived = a.Server.InThread("th", All, Ben, "Re: Plan", "an archived mail", seen: true, date: Day.AddHours(2));
        await kit.SyncAsync(a);
        return (kit, a, first, own, archived);
    }

    private static string Page(Reader who, MailHeader mail) => ReadingKit.Address(who, mail.GmailId) + "?from=" + Uri.EscapeDataString(Back);

    /// <summary>The fields the page's organizing form holds, plus the button pressed.</summary>
    private static async Task<List<KeyValuePair<string, string>>> FormAsync(ReadingKit kit, Reader who, MailHeader mail, string action)
    {
        var page = await (await kit.GetAsync(who, Page(who, mail))).Content.ReadAsStringAsync();
        // only the organizing form: the frame around the page has forms of its own, also with a "next"
        var form = Regex.Match(page, "<form[^>]*id=\"organize\".*?</form>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(form);
        var fields = Hidden().Matches(form).Select(m => new KeyValuePair<string, string>(m.Groups["name"].Value, WebUtility.HtmlDecode(m.Groups["value"].Value))).ToList();
        Assert.Contains(fields, f => f.Key == "account");
        Assert.Contains($"value=\"{action}\"", page);
        fields.Add(new("do", action));
        return fields;
    }

    private static string Cookie(HttpResponseMessage answer) => Uri.UnescapeDataString(string.Join('\n', answer.Headers.TryGetValues("Set-Cookie", out var set) ? set : []));

    /// <summary>Presses the toast's "Rückgängig": posts to the address the hint holds.</summary>
    private static async Task<HttpResponseMessage> UndoAsync(ReadingKit kit, Reader who, HttpResponseMessage answer)
    {
        var raw = string.Join('\n', answer.Headers.GetValues("Set-Cookie"));
        var address = Regex.Match(Uri.UnescapeDataString(raw), @"/mail/undo\?u=[^|;]+").Value;
        Assert.NotEmpty(address);
        return await kit.PostAsync(who, address, []);
    }

    private static List<string> FoldersOf(FakeMailServer server, MailHeader mail) => [.. server.Mails.Where(m => m.GmailId == mail.GmailId).Select(m => m.FolderId).Order(StringComparer.Ordinal)];

    private static void AssertBackToTheList(HttpResponseMessage answer, string hint)
    {
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        Assert.Equal(Back, answer.Headers.Location!.OriginalString);
        Assert.Contains(hint, Cookie(answer));
        Assert.Contains("common.undo", Cookie(answer));
    }

    // the rows of the list beside the mail have actions of their own (their trash says nothing of what the opened mail offers)
    private static string WithoutRows(string page) => System.Text.RegularExpressions.Regex.Replace(page, "<form class=\"split-acts\".*?</form>", "", System.Text.RegularExpressions.RegexOptions.Singleline);

    [Fact]
    public async Task The_page_offers_what_fits_the_conversation()
    {
        var (kit, a, first, _, _) = await StartAsync();
        await using var disposing = kit;
        var page = await kit.PageAsync(a, Page(a, first));
        foreach (var action in new[] { "archive", "move", "trash", "star", "unread" }) Assert.Contains($"value=\"{action}\"", page);
        Assert.DoesNotContain("value=\"unstar\"", page);
        Assert.DoesNotContain("value=\"restore\"", page);
        Assert.DoesNotContain("delete_forever", page);
        Assert.Contains("mode=reply", page);

        // nothing shown lies in the inbox: no "Archivieren"
        var filed = a.Server.InThread("lab", Label, Ben, "Filed", "in a label", seen: true);
        await kit.SyncAsync(a);
        var label = WithoutRows(await kit.PageAsync(a, ReadingKit.Address(a, filed.GmailId)));
        Assert.DoesNotContain("value=\"archive\"", label);
        Assert.Contains("value=\"move\"", label);

        // who may only read is offered no action
        var viewer = await kit.PersonAsync("Vera Views", role: "viewer", address: "vera@example.com");
        var seen = viewer.Server.InThread("v", Inbox, Ben, "Look", "only", seen: true);
        await kit.SyncAsync(viewer);
        Assert.DoesNotContain("value=\"trash\"", await kit.PageAsync(viewer, ReadingKit.Address(viewer, seen.GmailId)));
    }

    [Fact]
    public async Task Archive_takes_the_inbox_mails_leads_back_and_Undo_brings_them_back()
    {
        var (kit, a, first, own, archived) = await StartAsync();
        await using var disposing = kit;

        var answer = await kit.PostAsync(a, "/mail/act", await FormAsync(kit, a, first, "archive"));
        AssertBackToTheList(answer, "hint.org.archive_one|n=1");
        Assert.Equal([All], FoldersOf(a.Server, first));
        Assert.Equal([Sent], FoldersOf(a.Server, own));
        Assert.Equal([All], FoldersOf(a.Server, archived));

        var undone = await UndoAsync(kit, a, answer);
        Assert.StartsWith("/mail/" + a.Account.ToString("D") + "/" + first.GmailId, undone.Headers.Location!.OriginalString);          // and opens it again
        Assert.Equal([Inbox], FoldersOf(a.Server, first));
    }

    [Fact]
    public async Task Trash_takes_every_mail_of_the_conversation_also_the_archived_one_and_Undo_puts_each_back()
    {
        var (kit, a, first, own, archived) = await StartAsync();
        await using var disposing = kit;

        var answer = await kit.PostAsync(a, "/mail/act", await FormAsync(kit, a, first, "trash"));
        AssertBackToTheList(answer, "hint.org.trash|n=3");
        foreach (var mail in new[] { first, own, archived }) Assert.Equal([Trash], FoldersOf(a.Server, mail));

        await UndoAsync(kit, a, answer);
        Assert.Equal([Inbox], FoldersOf(a.Server, first));
        Assert.Equal([Sent], FoldersOf(a.Server, own));
        Assert.Equal([All], FoldersOf(a.Server, archived));
    }

    [Fact]
    public async Task Move_asks_for_the_folder_first_then_moves_the_conversation_and_Undo_takes_it_back()
    {
        var (kit, a, first, own, archived) = await StartAsync();
        await using var disposing = kit;

        var fields = await FormAsync(kit, a, first, "move");
        var ask = await kit.PostAsync(a, "/mail/act", fields);
        Assert.Equal(HttpStatusCode.OK, ask.StatusCode);
        var dialog = await ask.Content.ReadAsStringAsync();
        Assert.Contains("name=\"target\"", dialog);
        Assert.Contains($"value=\"{Label}\"", dialog);
        Assert.Empty(a.Server.Moves);

        var answer = await kit.PostAsync(a, "/mail/act", [.. fields.Where(f => f.Key != "do"), new("do", "move_to"), new("target", Label)]);
        AssertBackToTheList(answer, "hint.org.move|n=2");
        foreach (var mail in new[] { first, archived }) Assert.Contains(Label, FoldersOf(a.Server, mail));
        Assert.DoesNotContain(Inbox, FoldersOf(a.Server, first));
        Assert.Equal([Sent], FoldersOf(a.Server, own));          // the person's own answer stays with the sent mail

        await UndoAsync(kit, a, answer);
        Assert.Equal([Inbox], FoldersOf(a.Server, first));
        Assert.Equal([Sent], FoldersOf(a.Server, own));
    }

    [Fact]
    public async Task Move_takes_an_inbox_mail_out_of_the_inbox_also_when_it_carries_the_label_already()
    {
        var (kit, a, first, _, _) = await StartAsync();
        await using var disposing = kit;
        a.Server.Mails.Add(first with { FolderId = Label, Uid = 900 });
        await kit.SyncAsync(a);

        var fields = await FormAsync(kit, a, first, "move");
        var answer = await kit.PostAsync(a, "/mail/act", [.. fields.Where(f => f.Key != "do"), new("do", "move_to"), new("target", Label)]);
        AssertBackToTheList(answer, "hint.org.move");
        var folders = FoldersOf(a.Server, first);
        Assert.Contains(Label, folders);
        Assert.DoesNotContain(Inbox, folders);
    }

    [Fact]
    public async Task A_step_on_more_than_a_hundred_mails_is_taken_back_as_a_whole()
    {
        var kit = await ReadingKit.StartAsync();
        await using var disposing = kit;
        var a = await kit.PersonAsync("Anna Many");
        var mails = Enumerable.Range(0, 101).Select(i => a.Server.InThread("many", Inbox, Ben, "Many", "mail " + i, date: Day.AddMinutes(i))).ToList();
        await kit.SyncAsync(a);

        var answer = await kit.PostAsync(a, "/mail/act", [new("account", a.Account.ToString("D")), .. mails.Select(m => new KeyValuePair<string, string>("id", m.GmailId)), new("next", Back), new("do", "trash")]);
        AssertBackToTheList(answer, "hint.org.trash|n=101");
        Assert.All(mails, m => Assert.Equal([Trash], FoldersOf(a.Server, m)));

        await UndoAsync(kit, a, answer);
        Assert.All(mails, m => Assert.Equal([Inbox], FoldersOf(a.Server, m)));
    }

    [Fact]
    public async Task Star_stays_on_the_page_and_can_be_taken_off_again()
    {
        var (kit, a, first, own, archived) = await StartAsync();
        await using var disposing = kit;
        var here = Page(a, first);

        var answer = await kit.PostAsync(a, "/mail/act", await FormAsync(kit, a, first, "star"));
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        Assert.Equal(here, answer.Headers.Location!.OriginalString);
        Assert.Contains("hint.org.star|n=3", Cookie(answer));
        Assert.All(a.Server.Mails, m => Assert.True(m.Starred));

        var off = await kit.PostAsync(a, "/mail/act", await FormAsync(kit, a, first, "unstar"));
        Assert.Equal(here, off.Headers.Location!.OriginalString);
        Assert.All(a.Server.Mails, m => Assert.False(m.Starred));

        var back = await UndoAsync(kit, a, off);
        Assert.Equal(here, back.Headers.Location!.OriginalString);
        Assert.All(a.Server.Mails, m => Assert.True(m.Starred));
    }

    [Fact]
    public async Task Unread_leads_back_to_the_list_and_the_mails_stay_unread()
    {
        var (kit, a, first, _, _) = await StartAsync();
        await using var disposing = kit;
        var fields = await FormAsync(kit, a, first, "unread");          // opening it has marked it read
        Assert.All(a.Server.Mails, m => Assert.True(m.Seen));

        var answer = await kit.PostAsync(a, "/mail/act", fields);
        AssertBackToTheList(answer, "hint.org.unread|n=3");
        await kit.PageAsync(a, Back);          // the list the person lands on marks nothing
        Assert.All(a.Server.Mails, m => Assert.False(m.Seen));
        Assert.All(await kit.CacheAsync(a), m => Assert.False(m.Seen));

        await UndoAsync(kit, a, answer);
        Assert.All(a.Server.Mails, m => Assert.True(m.Seen));
    }

    [Fact]
    public async Task In_the_trash_a_conversation_is_restored_or_after_one_question_deleted_for_good()
    {
        var (kit, a, first, own, _) = await StartAsync(deleteForever: true);
        await using var disposing = kit;
        var binned = a.Server.InThread("bin", Trash, Ben, "Old", "in the bin", seen: true);
        var other = a.Server.InThread("bin2", Trash, Ben, "Older", "also", seen: true);
        await kit.SyncAsync(a);

        var page = WithoutRows(await kit.PageAsync(a, ReadingKit.Address(a, binned.GmailId)));
        Assert.Contains("value=\"restore\"", page);
        Assert.Contains("value=\"delete_forever\"", page);
        foreach (var action in new[] { "archive", "move", "trash", "star", "unread" }) Assert.DoesNotContain($"name=\"do\" value=\"{action}\"", page);

        var restored = await kit.PostAsync(a, "/mail/act", await FormAsync(kit, a, binned, "restore"));
        Assert.Equal(Back, restored.Headers.Location!.OriginalString);
        Assert.Contains("hint.org.restore_one|n=1", Cookie(restored));
        Assert.Equal([Inbox], FoldersOf(a.Server, binned));

        var fields = await FormAsync(kit, a, other, "delete_forever");
        var confirm = await kit.PostAsync(a, "/mail/act", fields);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("delete_forever_yes", await confirm.Content.ReadAsStringAsync());
        Assert.Empty(a.Server.Deleted);

        var deleted = await kit.PostAsync(a, "/mail/act", [.. fields.Where(f => f.Key != "do"), new("do", "delete_forever_yes")]);
        Assert.Equal(Back, deleted.Headers.Location!.OriginalString);
        Assert.Contains("hint.org.delete_forever_one|n=1", Cookie(deleted));
        Assert.DoesNotContain(a.Server.Mails, m => m.GmailId == other.GmailId);
        Assert.Equal([Inbox], FoldersOf(a.Server, first));          // only the conversation shown
        Assert.Equal([Sent], FoldersOf(a.Server, own));
    }

    [Fact]
    public async Task Another_persons_account_is_not_found()
    {
        var (kit, a, first, _, _) = await StartAsync();
        await using var disposing = kit;
        var b = await kit.PersonAsync("Bert Else", address: "bert@example.com");
        var answer = await kit.PostAsync(b, "/mail/act", [new("account", a.Account.ToString("D")), new("id", first.GmailId), new("next", "/"), new("do", "trash")]);
        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        Assert.Equal([Inbox], FoldersOf(a.Server, first));
        Assert.Empty(a.Server.Moves);
    }
}
