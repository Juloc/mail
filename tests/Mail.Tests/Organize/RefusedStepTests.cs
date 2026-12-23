using System.Net;
using Base.Data;
using Mail.Tests.Fakes;

namespace Mail.Tests.Organize;

/// <summary>A step on chosen mails that cannot be done says why: as a small question over the page when the script asks (base loads the page anew after a redirect, so words on the list would be lost), else on the list.</summary>
public sealed class RefusedStepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, string Body, string Location)> ActAsync(ToolHarness h, Person who, bool dialog, params KeyValuePair<string, string>[] fields)
    {
        var page = await h.Kit.Client.SendAsync(h.Kit.Get("/", who.Session), Ct);
        var token = System.Text.RegularExpressions.Regex.Match(await page.Content.ReadAsStringAsync(Ct), "name=\"_token\" value=\"([^\"]+)\"").Groups[1].Value;
        var post = new HttpRequestMessage(HttpMethod.Post, "/mail/act") { Content = new FormUrlEncodedContent(fields.Append(new("_token", token))) };
        post.Headers.Add("Cookie", h.Kit.Get("/", who.Session).Headers.GetValues("Cookie").Single());
        post.Headers.Add("Origin", "http://localhost");
        if (dialog) { post.Headers.Add("X-Base", "1"); post.Headers.Add("X-Base-Dialog", "1"); }
        var answer = await h.Kit.Client.SendAsync(post, Ct);
        return (answer.StatusCode, WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct)), answer.Headers.Location?.OriginalString ?? "");
    }

    private static async Task<Guid> RowAsync(ToolHarness h, Person who, string gmailId) =>
        (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and gmail_id = $2", static r => r.GetGuid(0), Ct, who.Id, gmailId)).Single();

    [Fact]
    public async Task Moving_mails_of_two_accounts_says_why()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Work");
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Here");
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox')", Ct, mia.Id, work);
        await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size) values ($1, $2, 'INBOX', 1, 'w1', 't', 'a@example.com', 'There', now(), 'x', true, false, false, 1)", Ct, mia.Id, work);
        KeyValuePair<string, string>[] fields = [new("do", "move"), new("m", (await RowAsync(h, mia, m.GmailId)).ToString("D")), new("m", (await RowAsync(h, mia, "w1")).ToString("D")), new("next", "/")];

        var over = await ActAsync(h, mia, dialog: true, fields);
        Assert.Equal(HttpStatusCode.OK, over.Status);
        Assert.Contains("class=\"sheet", over.Body);
        Assert.Contains("Wähle zum Verschieben Mails aus nur einem Konto.", over.Body);

        var plain = await ActAsync(h, mia, dialog: false, fields);
        Assert.Equal(HttpStatusCode.SeeOther, plain.Status);
        Assert.Contains("why=organize.one_account", plain.Location);
    }

    [Fact]
    public async Task A_star_the_account_does_not_answer_and_an_archive_that_is_not_there_say_why()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Here");
        var row = (await RowAsync(h, mia, m.GmailId)).ToString("D");
        h.Server.FailWrites = true;

        var star = await ActAsync(h, mia, dialog: true, new("do", "star"), new("m", row), new("next", "/"));
        Assert.Equal(HttpStatusCode.OK, star.Status);
        Assert.Contains("antwortet gerade nicht.", star.Body);

        h.Server.FailWrites = false;
        h.Server.Folders.RemoveAll(f => f.Role == "all");
        var archive = await ActAsync(h, mia, dialog: true, new("do", "archive"), new("m", row), new("next", "/"));
        Assert.Equal(HttpStatusCode.OK, archive.Status);
        Assert.Contains("kein Archiv", archive.Body);
        var plain = await ActAsync(h, mia, dialog: false, new("do", "archive"), new("m", row), new("next", "/"));
        Assert.Contains("why=organize.no_archive", plain.Location);
    }

    [Fact]
    public async Task The_question_for_a_folder_is_searched_by_typing_when_the_list_is_long_and_lists_and_mails_open_it_over_the_page()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Here");
        for (var i = 1; i <= 8; i++) await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, $3, $3, 'label')", Ct, mia.Id, mia.Account, "Projekt " + i);

        var ask = await ActAsync(h, mia, dialog: true, new("do", "move"), new("m", (await RowAsync(h, mia, m.GmailId)).ToString("D")), new("next", "/"));

        Assert.Contains("data-search", ask.Body);
        foreach (var page in new[] { "/", $"/mail/{mia.Account:D}/{m.GmailId}" })
            Assert.Contains("/m/MailMove.js", await (await h.Kit.Client.SendAsync(h.Kit.Get(page, mia.Session), Ct)).Content.ReadAsStringAsync(Ct));
    }
}
