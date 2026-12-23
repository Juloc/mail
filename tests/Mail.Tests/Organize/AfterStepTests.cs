using System.Net;
using Base.Data;
using Mail.Organize;

namespace Mail.Tests.Organize;

/// <summary>What a step on mails leaves behind (round 15): the mail stands where it went at once, and a step that fails is said on the list. Made-up mail only (SEC-06).</summary>
public sealed class AfterStepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<long> InAsync(ToolHarness h, Person who, string folder, string gmail) =>
        h.Data.Write.ScalarAsync<long>("select count(*) from mail_header where owner_id = $1 and folder_id = $2 and gmail_id = $3", Ct, who.Id, folder, gmail);

    private static async Task<string> PageAsync(ToolHarness h, Person who, string url) =>
        WebUtility.HtmlDecode(await (await h.Kit.Client.SendAsync(h.Kit.Get(url, who.Session), Ct)).Content.ReadAsStringAsync(Ct));

    [Fact]
    public async Task A_trashed_and_a_restored_mail_stand_in_their_new_place_at_once_and_once_and_undo_brings_them_back()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Weg damit");

        var trashed = await h.RunAsync(mia, h.Svc<TrashMail>(), new MailSelection(mia.Account, OrganizeTests.Inbox, [m.GmailId]));
        Assert.True(trashed.Ok);
        Assert.Equal((0, 1), (await InAsync(h, mia, OrganizeTests.Inbox, m.GmailId), await InAsync(h, mia, OrganizeTests.Trash, m.GmailId)));
        Assert.Contains("Weg damit", await PageAsync(h, mia, "/trash"));

        Assert.True((await h.RunAsync(mia, h.Svc<RestoreMail>(), new MailSelection(mia.Account, OrganizeTests.Trash, [m.GmailId]))).Ok);
        Assert.Equal((1, 0), (await InAsync(h, mia, OrganizeTests.Inbox, m.GmailId), await InAsync(h, mia, OrganizeTests.Trash, m.GmailId)));
        Assert.Contains("Weg damit", await PageAsync(h, mia, "/"));
    }
}
