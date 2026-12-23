using System.Net;
using Base.Data;
using Base.Service;
using Mail.Organize;
using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public async Task A_step_the_mailbox_refuses_leaves_the_person_on_the_list_with_words()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Bleibt");
        var row = (await h.Data.Write.QueryAsync("select row_id from mail_header where owner_id = $1 and gmail_id = $2", static r => r.GetGuid(0), Ct, mia.Id, m.GmailId)).Single();
        h.Server.FailWrites = true;

        var answer = await OrganizeTests.PostFieldsAsync(h, mia, "/mail/act", [new("do", "star"), new("m", row.ToString("D")), new("next", "/")]);
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        var page = await PageAsync(h, mia, answer.Headers.Location!.OriginalString);
        Assert.Contains("antwortet gerade nicht. Es wurde nichts geändert.", page);
        Assert.Contains("Bleibt", page);
        // words only for what Mail knows: an address cannot make the page say anything else (base's pager keeps the address's query in its own links, encoded; that says nothing)
        var made = await PageAsync(h, mia, "/?failed=" + Guid.NewGuid().ToString("D") + "&why=evil");
        Assert.DoesNotContain("evil", System.Text.RegularExpressions.Regex.Replace(made, "href=\"[^\"]*\"", ""));
    }

    [Fact]
    public async Task A_request_stopped_while_the_new_heads_are_read_leaves_a_working_undo()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Weg damit");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        h.Server.OnHeadersOf = () => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); };

        await using (var scope = h.Kit.App.Services.CreateAsyncScope())
        {
            var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
            await request.ResolveCallerAsync(mia.Session, Ct);
            try { await request.Run(h.Svc<TrashMail>(), new MailSelection(mia.Account, OrganizeTests.Inbox, [m.GmailId]), stop.Token); }
            catch (OperationCanceledException) { }
        }

        h.Server.OnHeadersOf = null;
        Assert.Equal(OrganizeTests.Trash, Assert.Single(h.Server.Mails, x => x.GmailId == m.GmailId).FolderId);
        var step = (await h.Data.Write.QueryAsync("select id from mail_undo where owner_id = $1", static r => r.GetGuid(0), Ct, mia.Id)).Single();
        Assert.True((await h.RunAsync(mia, h.Svc<UndoOrganize>(), step)).Ok);
        Assert.Equal(OrganizeTests.Inbox, Assert.Single(h.Server.Mails, x => x.GmailId == m.GmailId).FolderId);
    }
}
