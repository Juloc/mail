using System.Net;
using Base.Data;
using Mail.Inbox;
using Mail.Places;

namespace Mail.Tests.Inbox;

/// <summary>Sent mail and drafts say whom they are to, and sort by it (round 15). Made-up names only (SEC-06).</summary>
public sealed class RecipientColumnTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task SeedAsync(ToolHarness h, Person who, string role, params (uint Uid, string To)[] mails)
    {
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, $3, $3, $4)", Ct, who.Id, who.Account, role, role);
        foreach (var (uid, to) in mails)
            await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size, to_text) values ($1, $2, $3, $4, $5, $5, 'Mia <mia@example.com>', 'Hallo', now() - make_interval(mins => $4::int), 'x', true, false, false, 10, $6)",
                Ct, who.Id, who.Account, role, (long)uid, role + uid, to);
    }

    [Fact]
    public async Task Sent_shows_the_first_recipient_and_how_many_more_and_a_draft_without_one_says_so()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await SeedAsync(h, mia, "sent", (1, "Zoe Beispiel <zoe@example.com>\nBen <ben@example.com>\ncarl@example.com"), (2, "anna@example.com"));
        await SeedAsync(h, mia, "drafts", (3, ""));

        async Task<string> Page(string url) => WebUtility.HtmlDecode(await (await h.Kit.Client.SendAsync(h.Kit.Get(url, mia.Session), Ct)).Content.ReadAsStringAsync(Ct));
        var sent = await Page("/sent");
        Assert.Contains("Zoe Beispiel +2", sent);
        Assert.Contains("anna@example.com", sent);
        Assert.Contains(">An<", sent.Replace("\n", ""));
        Assert.Contains("Kein Empfänger", await Page("/drafts"));

        var up = (await h.RunAsync(mia, h.Svc<ListMail>(), new MailQuery("sent", Sort: MailSort.From, Ascending: true))).Value.Items.Items;
        Assert.Equal(["anna@example.com", "Zoe Beispiel"], up.Select(r => SenderName.Recipients(r.To).First));
    }
}
