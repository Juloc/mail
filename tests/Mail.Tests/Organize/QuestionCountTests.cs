using System.Net;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Tidy;
using Mail.Tests.Tidy;

namespace Mail.Tests;

/// <summary>C-33: a question says what will really go, every copy of a mail counted, and a press that would take more than it said is asked again.</summary>
public sealed class QuestionCountTests
{
    private const string Trash = OrganizeTests.Trash, Inbox = OrganizeTests.Inbox;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // the same mail once more in its folder, at the server and in the copy
    private static async Task AgainAsync(ToolHarness h, Guid account, MailHeader mail)
    {
        var uid = h.Server.Mails.Where(m => m.FolderId == mail.FolderId).Max(m => m.Uid) + 1;
        h.Server.Mails.Add(mail with { Uid = uid });
        await h.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
            select owner_id, account_id, folder_id, $4, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size from mail_header where account_id = $1 and folder_id = $2 and uid = $3
            """, Ct, account, mail.FolderId, (long)mail.Uid, (long)uid);
    }

    private static async Task<(ToolHarness H, Person Mia, MailHeader Mail, string Row)> StartAsync()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        var mail = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, Trash, "In the bin");
        var row = (await h.Data.Write.QueryAsync("select row_id from mail_header where account_id = $1 and uid = $2 and folder_id = $3", r => r.GetGuid(0), Ct, mia.Account, (long)mail.Uid, Trash)).Single();
        return (h, mia, mail, row.ToString("D"));
    }

    private static async Task<(HttpStatusCode Status, string Html)> PostAsync(ToolHarness h, Person who, string action, string row, string? said = null)
    {
        List<KeyValuePair<string, string>> fields = [new("do", action), new("m", row), new("next", "/trash")];
        if (said is not null) fields.Add(new("n", said));
        var answer = await OrganizeTests.PostFieldsAsync(h, who, "/mail/act", fields);
        return (answer.StatusCode, WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Ct)));
    }

    [Fact]
    public async Task The_question_before_deleting_for_good_counts_every_copy_and_says_it_in_words()
    {
        var (h, mia, mail, row) = await StartAsync();
        await using var _ = h;
        await AgainAsync(h, mia.Account, mail);

        var (_, html) = await PostAsync(h, mia, "delete_forever", row);

        Assert.Contains("2 Mails endgültig löschen?", html);
        Assert.Contains("1 Mail, sie liegt 2-mal im Papierkorb.", html);
        Assert.Contains("name=\"n\" value=\"2\"", html);
        Assert.Equal(2, h.Server.Mails.Count);
        Assert.Equal(HttpStatusCode.SeeOther, (await PostAsync(h, mia, "delete_forever_yes", row, "2")).Status);
        Assert.Empty(h.Server.Mails);
    }

    [Fact]
    public async Task A_copy_that_arrives_after_the_question_is_asked_about_again_instead_of_deleted()
    {
        var (h, mia, mail, row) = await StartAsync();
        await using var _ = h;
        var (_, html) = await PostAsync(h, mia, "delete_forever", row);
        Assert.Contains("name=\"n\" value=\"1\"", html);
        await AgainAsync(h, mia.Account, mail);

        var (status, again) = await PostAsync(h, mia, "delete_forever_yes", row, "1");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Im Papierkorb liegt jetzt mehr", again);
        Assert.Contains("name=\"n\" value=\"2\"", again);
        Assert.Equal(2, h.Server.Mails.Count);
        Assert.Empty(h.Server.Deleted);
    }

    [Fact]
    public async Task The_question_to_the_AI_counts_every_copy_and_its_yes_takes_no_more()
    {
        var (h, mia, mail, _) = await StartAsync();
        await using var __ = h;
        var kept = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, Inbox, "Plan");
        var bin = new MailSelection(mia.Account, Trash, [mail.GmailId]);
        var box = new MailSelection(mia.Account, Inbox, [kept.GmailId]);

        Assert.StartsWith("Delete exactly these 1 mails", (await h.RunAsync(mia, h.Svc<PreviewDeleteForever>(), bin)).Value.Action);
        Assert.StartsWith("Move exactly these 1 mails", (await h.RunAsync(mia, h.Svc<PreviewTrashMail>(), box)).Value.Action);
        await AgainAsync(h, mia.Account, mail);
        await AgainAsync(h, mia.Account, kept);

        Assert.Equal("organize.more_than_said", (await h.RunAsync(mia, h.Svc<DeleteForever>(), bin)).Error!.Code);
        Assert.Equal("organize.more_than_said", (await h.RunAsync(mia, h.Svc<TrashMail>(), box)).Error!.Code);
        Assert.Empty(h.Server.Moves);
        Assert.Empty(h.Server.Deleted);

        Assert.StartsWith("Delete exactly these 2 mails", (await h.RunAsync(mia, h.Svc<PreviewDeleteForever>(), bin)).Value.Action);
        Assert.StartsWith("Move exactly these 2 mails", (await h.RunAsync(mia, h.Svc<PreviewTrashMail>(), box)).Value.Action);
        Assert.Equal(2, (await h.RunAsync(mia, h.Svc<DeleteForever>(), bin)).Value.Count);
        Assert.Equal(2, (await h.RunAsync(mia, h.Svc<TrashMail>(), box)).Value.Count);
    }

    [Fact]
    public async Task A_tidy_run_shows_every_copy_and_does_not_start_on_more_than_it_showed()
    {
        const string shop = "Shop <news@example.com>";
        await using var k = await GroupKit.StartAsync();
        var id = await k.AddAsync(shop, "News", unsubscribable: true);
        await k.AddAsync(shop, "News", unsubscribable: true, same: id);
        await k.LookAsync();

        Assert.Equal(2, (await k.GroupsAsync()).Groups.Single(g => g.Group == Groups.Newsletters).Count);

        var refused = await k.CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput([new CleanChoice(Groups.Newsletters) { Shown = 1 }]));
        Assert.Equal("tidy.more_than_shown", refused.Error!.Code);
        await k.WorkAsync();
        Assert.Empty(k.Server.Moves);

        var run = await k.TidyAsync(new CleanChoice(Groups.Newsletters) { Shown = 2 });
        Assert.Equal((2, 2), (run.Total, run.Moved));
    }
}
