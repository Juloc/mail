using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Tests.Organize;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tools;

/// <summary>
/// What every tool of Mail says it is (decision of 23 Dec): a step that can be taken back runs without a question, sending, deleting for good and rights ask; what holds a stranger's words says so. A new tool without a line here is red.
/// </summary>
public sealed class ToolMarkTableTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // name: (dangerous, goes out, foreign text). Goes out "null" is a read, which changes nothing.
    private static readonly Dictionary<string, (bool Dangerous, bool? GoesOut, bool Foreign)> Marks = new()
    {
        ["list_folders"] = (false, null, true), ["list_mail"] = (false, null, true), ["search_mail"] = (false, null, true), ["read_mail"] = (false, null, true), ["read_thread"] = (false, null, true),
        ["digest"] = (false, null, true), ["read_tidy_groups"] = (false, null, true), ["read_tidy_senders"] = (false, null, true), ["read_tidy_mails"] = (false, null, true), ["read_tidy_look"] = (false, null, false), ["refuse_tidy"] = (false, false, false),
        ["clean_groups"] = (false, false, false), ["undo_clean_run"] = (false, false, false), ["read_tidy_run"] = (false, null, false), ["read_tidy_rules"] = (false, null, true),
        // a rule moves mail on its own later; unsubscribing reaches the sender
        ["save_tidy_rule"] = (true, false, false), ["delete_tidy_rule"] = (true, false, false), ["unsubscribe_sender"] = (true, true, true), ["read_unsubscribe"] = (false, false, true), ["read_tidy"] = (false, null, true), ["read_coupons"] = (false, null, true),
        ["send_proposal"] = (true, true, true), ["delete_forever"] = (true, false, true), ["remove_mailbox"] = (true, false, false), ["set_mailbox_options"] = (true, false, true),
        ["archive_mail"] = (false, false, false), ["move_mail"] = (false, false, false), ["restore_mail"] = (false, false, false), ["trash_mail"] = (false, false, true),
        ["set_read"] = (false, false, false), ["set_star"] = (false, false, false), ["apply_tidy"] = (false, false, false), ["check_mailbox"] = (false, false, false),
        ["propose_send"] = (false, false, false), ["propose_draft"] = (false, false, false), ["propose_move"] = (false, false, false), ["drop_proposal"] = (false, false, false),
        // draft_proposal answers nothing, and base takes "foreign text" only from a tool that answers
        ["draft_proposal"] = (false, false, false), ["move_proposal"] = (false, false, true),
        ["finish_coupon"] = (false, false, false), ["reopen_coupon"] = (false, false, false), ["undo_send"] = (false, false, false), ["undo_organize"] = (false, false, false),
        ["undo_tidy"] = (false, false, false), ["undo_move_proposal"] = (false, false, false), ["undo_mailbox_options"] = (false, false, false),
    };

    [Fact]
    public async Task Every_tool_is_named_with_its_three_marks()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var services = h.Kit.App.Services.GetServices<IService>().ToList();
        var tools = services.Where(s => ToolMarks.IsTool(s.GetType()) && s.GetType().Assembly == typeof(TrashMail).Assembly).ToDictionary(s => ToolMarks.Name(s.GetType()), s => s.Info);
        Assert.Equal(Marks.Keys.Order(), tools.Keys.Order());
        foreach (var (name, expected) in Marks)
        {
            var info = tools[name];
            Assert.True(expected == (info.Danger == Danger.Dangerous, info.GoesOut, info.ForeignText), $"{name}: {info.Danger}, {info.GoesOut}, {info.ForeignText}");
        }
        Assert.Empty(ToolMarks.UnsaidOut(services));
        Assert.Equal(typeof(UndoOrganize), tools["trash_mail"].Undo);
    }

    [Fact]
    public async Task A_trashed_mail_comes_back_with_its_labels_through_the_tool_door()
    {
        var (h, mia) = await OrganizeTests.StartAsync();
        await using var _ = h;
        var m = await OrganizeTests.MailAsync(h, h.Server, mia.Id, mia.Account, OrganizeTests.Inbox, "Mit Etikett");
        h.Server.Label(m, OrganizeTests.Label);
        await h.Data.Write.ExecAsync("insert into freed_tools (user_id, tool, mode, freed_at) values ($1, 'trash_mail', 'free', now()), ($1, 'undo_organize', 'free', now())", Ct, mia.Id);

        var (error, trashed) = await h.CallAsync(mia, "trash_mail", new { account = mia.Account, folder = OrganizeTests.Inbox, ids = new[] { m.GmailId } });
        Assert.False(error, trashed.ToJsonString());
        Assert.Equal([OrganizeTests.Trash], h.Server.Mails.Where(x => x.GmailId == m.GmailId).Select(x => x.FolderId));

        var (undoError, undone) = await h.CallAsync(mia, "undo_organize", new { id = ToolHarness.P(trashed, "id")!.GetValue<string>() });
        Assert.False(undoError, undone.ToJsonString());
        Assert.Equal([OrganizeTests.Label, OrganizeTests.Inbox], h.Server.Mails.Where(x => x.GmailId == m.GmailId).Select(x => x.FolderId).Order(StringComparer.Ordinal));
    }
}
