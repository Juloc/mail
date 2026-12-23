using Base.Data;
using Mail.Sync;

namespace Mail.Tests.Inbox;

/// <summary>Drafts copied before Mail kept the recipients get them in the next round, as sent mail does. Made-up names only (SEC-06).</summary>
public sealed class DraftRecipientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_draft_copied_without_its_recipients_gets_them_in_the_next_round()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var draft = h.Server.Add("[Gmail]/Drafts", "me@example.com", "Halb", "Text");
        h.Server.Mails[h.Server.Mails.IndexOf(draft)] = draft with { To = "Zoe Beispiel <zoe@example.com>" };

        async Task RoundAsync()
        {
            await using var server = (await h.Factory.OpenAsync(mia.Id, mia.Account, Ct))!;
            await h.Svc<SyncRound>().RunAsync(mia.Id, mia.Account, server, Ct);
        }

        await RoundAsync();
        await h.Data.Write.ExecAsync("update mail_header set to_text = null where owner_id = $1", Ct, mia.Id);
        await RoundAsync();
        Assert.Equal("Zoe Beispiel <zoe@example.com>", (await h.Data.Write.QueryAsync("select to_text from mail_header where owner_id = $1 and folder_id = '[Gmail]/Drafts'", static r => r.GetString(0), Ct, mia.Id)).Single());
    }
}
