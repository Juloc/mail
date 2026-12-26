using Mail.Tests.Reading;

namespace Mail.Tests.Places;

/// <summary>The list column as a page: a person who may not change mail has no gestures and no keys, and a draft opens in the writing window. Made-up mail only (SEC-06).</summary>
public sealed class ColumnPageTests
{
    [Fact]
    public async Task Without_mail_write_the_list_has_no_gestures_no_form_and_no_organizing_keys()
    {
        await using var kit = await ReadingKit.StartAsync();
        var writer = await kit.PersonAsync("Anna Writer");
        var viewer = await kit.PersonAsync("Vera Viewer", "viewer", "vera@example.com");
        foreach (var who in new[] { writer, viewer })
        {
            who.Server.InThread("th", "INBOX", "Ben Muster <ben@example.com>", "Plan", "the words");
            await kit.SyncAsync(who);
        }

        var may = await kit.PageAsync(writer, "/");
        var mayNot = await kit.PageAsync(viewer, "/");
        foreach (var mark in new[] { "id=\"sel\"", "name=\"do\"", "value=\"archive\"", "data-gestures" })
        {
            Assert.Contains(mark, may);
            Assert.DoesNotContain(mark, mayNot);
        }
    }

    [Fact]
    public async Task A_row_in_the_drafts_leads_to_the_writing_window()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Draft");
        var draft = a.Server.Add("[Gmail]/Drafts", "me@example.com", "Halb", "Text");
        await kit.SyncAsync(a);

        var page = await kit.PageAsync(a, "/drafts");
        Assert.Contains($"href=\"/compose?account={a.Account:D}&draft={draft.GmailId}#", page);
    }
}
