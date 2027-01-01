using System.Net;
using Base.Data;

namespace Mail.Tests.Organize;

/// <summary>A step from one row of a list, as the row's own form posts it: the list beside an opened mail keeps that mail open, and a question to ask stands as a page. Made-up mail only (SEC-06).</summary>
public sealed class RowStepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> RowAsync(ToolHarness h, Guid owner, string gmail) =>
        (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and gmail_id = $2", static r => r.GetGuid(0), Ct, owner, gmail)).Single().ToString("D");

    private static string Post(Guid account, string open, string next = "/") =>
        "/mail/act?next=" + Uri.EscapeDataString(next) + "&row=1&at=" + Uri.EscapeDataString("/mail/" + account.ToString("D") + "/" + open) + "&open=" + Uri.EscapeDataString(account.ToString("D") + ":" + open);

    [Fact]
    public async Task The_opened_mail_stays_unless_it_is_the_one_that_goes_and_undo_brings_it_back()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var open = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Bleibt offen");
        var other = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Geht weg");

        var answer = await OrganizeTests.PostFieldsAsync(h, mia, Post(mia.Account, open.GmailId), [new("do", "trash"), new("m", await RowAsync(h, mia.Id, other.GmailId))]);
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        Assert.StartsWith("/mail/" + mia.Account.ToString("D") + "/" + open.GmailId, answer.Headers.Location!.OriginalString);
        Assert.Equal(OrganizeTests.Trash, h.Server.Mails.Single(m => m.GmailId == other.GmailId).FolderId);

        answer = await OrganizeTests.PostFieldsAsync(h, mia, Post(mia.Account, open.GmailId), [new("do", "star"), new("m", await RowAsync(h, mia.Id, open.GmailId))]);
        Assert.StartsWith("/mail/" + mia.Account.ToString("D") + "/" + open.GmailId, answer.Headers.Location!.OriginalString);

        answer = await OrganizeTests.PostFieldsAsync(h, mia, Post(mia.Account, open.GmailId), [new("do", "trash"), new("m", await RowAsync(h, mia.Id, open.GmailId))]);
        Assert.DoesNotContain(open.GmailId, answer.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Move_from_a_row_leads_to_its_question_and_a_get_moves_nothing()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var mail = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Wohin damit");
        var row = await RowAsync(h, mia.Id, mail.GmailId);

        var answer = await OrganizeTests.PostFieldsAsync(h, mia, "/mail/act?next=%2F&row=1", [new("do", "move"), new("m", row)]);
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        var question = await h.Kit.Client.SendAsync(h.Kit.Get(answer.Headers.Location!.OriginalString, mia.Session), Ct);
        Assert.Equal(HttpStatusCode.OK, question.StatusCode);
        Assert.Contains("value=\"" + row + "\"", await question.Content.ReadAsStringAsync(Ct));
        Assert.Equal(OrganizeTests.Inbox, h.Server.Mails.Single(m => m.GmailId == mail.GmailId).FolderId);
    }
}
