using Mail.Organize;
using Mail.Tests.Mailbox;

namespace Mail.Tests;

/// <summary>GreenMail gives mails no lasting id: the app never names a mail by its number alone, so move, read, star, trash and delete for good refuse and the server keeps everything as it was.</summary>
[Collection(GreenMailCollection.Name)]
public sealed class NoMailIdTests(GreenMailFixture gm)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task On_a_server_without_mail_ids_move_flag_and_delete_refuse_and_change_nothing()
    {
        gm.RequireDocker();
        var person = gm.NextAccount();
        await gm.CreateFoldersAsync(person, "Projects");
        await gm.RemakeFolderAsync(person, "Trash", "old one");
        await gm.DeliverAsync(person, "keep me", "text");
        await using var mail = await RealMail.StartAsync(person.Address, gm.ImapPort);
        await mail.SyncAsync();
        var inbox = await mail.CachedIdAsync("INBOX", "keep me");          // what the app holds as the mail's id: nothing
        var trash = await mail.CachedIdAsync("Trash", "old one");
        var number = (await mail.CachedUidAsync("INBOX", "keep me")).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(("", ""), (inbox, trash));

        async Task<List<string>> ServerAsync()
        {
            await using var s = await mail.OpenAsync();
            var all = new List<string>();
            foreach (var f in (await s.FoldersAsync(Ct)).OrderBy(f => f.Id, StringComparer.Ordinal))
                all.AddRange((await s.HeadersAsync(f.Id, 0, 100, Ct)).Select(h => $"{f.Id} {h.Uid} {h.Subject} {h.Seen} {h.Starred} [{h.GmailId}]"));
            return all;
        }

        var before = await ServerAsync();
        Assert.Equal(2, before.Count);
        Assert.All(before, line => Assert.EndsWith("[]", line));

        string?[] codes =
        [
            (await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, "INBOX", [inbox], "Projects"))).Error?.Code,
            (await mail.RunAsync<TrashMail, MailSelection, Organized>(new(mail.Id, "INBOX", [inbox]))).Error?.Code,
            (await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, "INBOX", [inbox], true))).Error?.Code,
            (await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, "INBOX", [inbox], true))).Error?.Code,
            (await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, "Trash", [trash]))).Error?.Code,
        ];
        Assert.All(codes, code => Assert.Equal("organize.no_id", code));
        // and a number passed off as an id finds nothing either
        Assert.NotNull((await mail.RunAsync<TrashMail, MailSelection, Organized>(new(mail.Id, "INBOX", [number]))).Error);
        Assert.NotNull((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, "INBOX", [number], true))).Error);
        Assert.Equal(before, await ServerAsync());
        Assert.Single(await mail.CacheAsync("INBOX"));
        Assert.Single(await mail.CacheAsync("Trash"));
    }
}
