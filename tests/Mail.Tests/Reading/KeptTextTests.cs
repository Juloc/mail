using System.Net;
using Base.Accounts;
using Base.Data;
using Mail.Data.Mailbox;
using Mail.Mailboxes;
using Mail.Reading;
using Mail.Tests.Fakes;
using Mail.Workers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Reading;

/// <summary>The texts kept on the server (DECISIONS 71): sealed, bound to their row, there for an opening, and gone when the mail, the mailbox or the person's access is gone. Every value is made up.</summary>
public sealed class KeptTextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ben = "Ben Muster <ben@example.com>";

    private static async Task<(ReadingKit Kit, Reader Who, MailHeader Mail)> StartAsync(string text = "the kept text of this mail")
    {
        var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Texts");
        var mail = a.Server.InThread("th", "INBOX", Ben, "Kept", text);
        await kit.SyncAsync(a);
        return (kit, a, mail);
    }

    private static T Of<T>(ReadingKit kit) where T : notnull => kit.Kit.App.Services.GetRequiredService<T>();

    private static async Task FillAsync(ReadingKit kit)
    {
        while (await Of<TextFiller>(kit).StepAsync(Ct)) { }
    }

    private static async Task<List<(Guid Account, string Id, byte[]? Sealed)>> RowsAsync(ReadingKit kit) =>
        await Of<NpgsqlDataSource>(kit).QueryAsync("select account_id, gmail_id, sealed from mail_text order by gmail_id", static r => (r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetFieldValue<byte[]>(2)), Ct);

    [Fact]
    public async Task A_kept_text_is_sealed_and_opens_without_asking_the_mailbox()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        await FillAsync(kit);
        var row = Assert.Single(await RowsAsync(kit));
        Assert.DoesNotContain("the kept text", System.Text.Encoding.UTF8.GetString(row.Sealed!));
        a.Server.Away = true;
        a.Server.Read.Clear();

        var page = await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId));

        Assert.Contains("the kept text of this mail", page);
        Assert.Empty(a.Server.Read);
    }

    [Fact]
    public async Task A_mail_kept_without_all_its_pictures_shows_its_text_at_once_and_gets_them_from_the_mailbox()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        a.Server.Body(mail, "the kept text", "<table><tr><td>the kept text<img src=\"cid:one\"><img src=\"cid:two\"></td></tr></table>");
        a.Server.Pictures[mail.GmailId] = [new InlinePicture("one", "image/png", new byte[200 * 1024]), new InlinePicture("two", "image/png", new byte[200 * 1024])];
        await FillAsync(kit);
        var at = ReadingKit.Address(a, mail.GmailId);

        // the mailbox does not answer: the text is there, nothing is said to be wrong
        a.Server.Away = true;
        var page = await kit.PageAsync(a, at);
        Assert.Contains("/html?own=0", page);
        Assert.False(page.Contains("Das Postfach braucht gerade lange") || page.Contains("The mailbox is slow right now"));
        Assert.Contains("the kept text", await kit.PageAsync(a, at + "/html?own=0"));

        a.Server.Away = false;
        a.Server.Delay = TimeSpan.FromSeconds(1);
        page = await kit.PageAsync(a, at);
        Assert.Contains("/html?own=0", page);
        var region = System.Text.RegularExpressions.Regex.Match(page, "data-region=\"conversation.top\" data-src=\"([^\"]+)\"").Groups[1].Value;
        var whole = await kit.PageAsync(a, region);
        Assert.Contains("/html\"", whole);
        Assert.Equal(2, (await kit.PageAsync(a, at + "/html")).Split("data:image/png").Length - 1);
    }

    [Fact]
    public async Task Sealed_bytes_moved_to_another_row_are_refused_and_another_key_reads_the_mailbox()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        var other = a.Server.InThread("th2", "INBOX", Ben, "Other", "the other text");
        await kit.SyncAsync(a);
        await FillAsync(kit);
        var db = Of<NpgsqlDataSource>(kit);
        var texts = Of<MailTexts>(kit);

        await db.ExecAsync("update mail_text set sealed = (select sealed from mail_text where gmail_id = $1) where gmail_id = $2", Ct, mail.GmailId, other.GmailId);
        Assert.Empty(await texts.GetAsync(a.Id, a.Account, [other.GmailId], Ct));
        Assert.Single(await texts.GetAsync(a.Id, a.Account, [mail.GmailId], Ct));

        // bytes that no key of this server opens
        await db.ExecAsync("update mail_text set sealed = $1", Ct, new Base.Accounts.SecretBox(Convert.ToBase64String(new byte[32])).EncryptBytes([1, 2, 3], a.Id));
        Assert.Contains("the kept text of this mail", await kit.PageAsync(a, ReadingKit.Address(a, mail.GmailId)));
    }

    [Fact]
    public async Task Filling_stops_at_the_days_amount_and_goes_on()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        for (var i = 0; i < TextFiller.AtOnce + 2; i++) a.Server.InThread("t" + i, "INBOX", Ben, "More", "more " + i);
        await kit.SyncAsync(a);
        var filler = Of<TextFiller>(kit);

        Assert.True(await filler.StepAsync(Ct, mostADay: 1));
        Assert.False(await filler.StepAsync(Ct, mostADay: 1));          // the day's amount is taken
        Assert.Equal(TextFiller.AtOnce, (await RowsAsync(kit)).Count);
        Assert.True(await filler.StepAsync(Ct));          // goes on where it stopped
        Assert.Equal(TextFiller.AtOnce + 3, (await RowsAsync(kit)).Count);

        // a refusal pauses the mailbox
        await Of<NpgsqlDataSource>(kit).ExecAsync("delete from mail_text", Ct);
        a.Server.Away = true;
        Assert.True(await filler.StepAsync(Ct));
        a.Server.Away = false;
        Assert.False(await filler.StepAsync(Ct));
    }

    [Fact]
    public async Task A_moved_mail_keeps_its_text_and_a_mail_in_no_folder_loses_it()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        await FillAsync(kit);
        var at = a.Server.Mails.FindIndex(m => m.GmailId == mail.GmailId);
        var body = a.Server.Bodies[("INBOX", mail.Uid)];
        a.Server.Mails[at] = a.Server.Mails[at] with { FolderId = "Familie" };
        a.Server.Bodies[("Familie", mail.Uid)] = body;
        await kit.SyncAsync(a);
        Assert.Single(await RowsAsync(kit));

        a.Server.Mails.RemoveAt(at);          // deleted for good
        await kit.SyncAsync(a);
        Assert.Empty(await RowsAsync(kit));
    }

    [Fact]
    public async Task A_removed_or_switched_off_mailbox_keeps_no_text()
    {
        var (kit, a, _) = await StartAsync();
        await using var __ = kit;
        await FillAsync(kit);
        Assert.True((await kit.RunAsync(a, sp => sp.GetRequiredService<SetKeepTexts>(), new KeepTextsInput(a.Account, false))).Ok);
        Assert.Empty(await RowsAsync(kit));
        await FillAsync(kit);
        Assert.Empty(await RowsAsync(kit));

        Assert.True((await kit.RunAsync(a, sp => sp.GetRequiredService<SetKeepTexts>(), new KeepTextsInput(a.Account, true))).Ok);
        await FillAsync(kit);
        Assert.Single(await RowsAsync(kit));
        await Of<AccountStore>(kit).ForgetCopyAsync(a.Id, a.Account, Ct);          // the mailbox points elsewhere now
        Assert.Empty(await RowsAsync(kit));

        await kit.SyncAsync(a);
        await FillAsync(kit);
        Assert.Single(await RowsAsync(kit));
        await Of<AccountStore>(kit).DeleteAsync(a.Id, a.Account, Ct);
        Assert.Empty(await RowsAsync(kit));
    }

    [Theory]
    [InlineData("state = 'blocked'")]
    [InlineData("hub_ended_at = now()")]
    public async Task A_person_whose_access_ends_keeps_no_text(string end)
    {
        var (kit, a, _) = await StartAsync();
        await using var __ = kit;
        await FillAsync(kit);
        var data = Of<DataSources>(kit);

        await using (var tx = await SqlTx.BeginAsync(data.Write, Ct))
        {
            foreach (var hook in kit.Kit.App.Services.GetServices<IAccessEnding>()) await hook.EndAsync(tx, a.Id, Ct);
            await tx.CommitAsync(Ct);
        }
        Assert.Empty(await RowsAsync(kit));

        // nothing comes back while it is ended
        await data.Write.ExecAsync($"update users set {end} where id = $1", Ct, a.Id);
        await FillAsync(kit);
        await Of<MailTexts>(kit).ForgetEndedAsync(Ct);
        Assert.Empty(await RowsAsync(kit));
    }

    [Fact]
    public async Task Another_person_sees_no_kept_text_and_the_dialog_says_how_far_it_is()
    {
        var (kit, a, mail) = await StartAsync();
        await using var _ = kit;
        await FillAsync(kit);
        var other = await kit.PersonAsync("Olga Other", address: "olga@example.com");

        Assert.Equal(HttpStatusCode.NotFound, (await kit.GetAsync(other, ReadingKit.Address(a, mail.GmailId))).StatusCode);
        Assert.Empty(await Of<MailTexts>(kit).GetAsync(other.Id, a.Account, [mail.GmailId], Ct));
        var dialog = await kit.PageAsync(a, $"/settings/mailboxes/{a.Account}");
        Assert.Contains("name=\"keep_texts\"", dialog);
        var question = await kit.PageAsync(a, $"/settings/mailboxes/{a.Account}/texts");
        Assert.Contains("1 ", question);
        Assert.False((await kit.RunAsync(other, sp => sp.GetRequiredService<SetKeepTexts>(), new KeepTextsInput(a.Account, false))).Ok);          // not hers to switch
        Assert.Single(await RowsAsync(kit));
    }
}
