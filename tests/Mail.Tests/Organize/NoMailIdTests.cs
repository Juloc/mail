using Mail.Organize;
using Mail.Tests.Mailbox;

namespace Mail.Tests;

/// <summary>GreenMail gives mails no lasting id, as most servers do: Mail makes one from the head of a mail, so move, read, star, trash and delete for good still name each mail by more than its number.</summary>
[Collection(GreenMailCollection.Name)]
public sealed class NoMailIdTests(GreenMailFixture gm)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task On_a_server_without_mail_ids_the_steps_find_each_mail_by_the_id_made_from_its_head()
    {
        gm.RequireDocker();
        var person = gm.NextAccount();
        await gm.CreateFoldersAsync(person, "Projects");
        await gm.RemakeFolderAsync(person, "Trash", "old one");
        await gm.DeliverAsync(person, "keep me", "text");
        await gm.DeliverAsync(person, "move me", "text");
        await using var mail = await RealMail.StartAsync(person.Address, gm.ImapPort);
        await mail.SyncAsync();
        var keep = await mail.CachedIdAsync("INBOX", "keep me");
        var move = await mail.CachedIdAsync("INBOX", "move me");
        var old = await mail.CachedIdAsync("Trash", "old one");
        var number = (await mail.CachedUidAsync("INBOX", "keep me")).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(new[] { keep, move, old }, id => Assert.StartsWith("x", id));
        Assert.Equal(3, new[] { keep, move, old }.Distinct().Count());

        // a number passed off as an id finds nothing
        Assert.NotNull((await mail.RunAsync<TrashMail, MailSelection, Organized>(new(mail.Id, "INBOX", [number]))).Error);
        Assert.NotNull((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, "INBOX", [number], true))).Error);

        Assert.Null((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, "INBOX", [keep], true))).Error);
        Assert.Null((await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, "INBOX", [keep], true))).Error);
        Assert.Null((await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, "INBOX", [move], "Projects"))).Error);
        Assert.Null((await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, "Trash", [old]))).Error);

        await using var server = await mail.OpenAsync();
        var inbox = Assert.Single(await server.HeadersAsync("INBOX", 0, 10, Ct));
        Assert.Equal(("keep me", true, true, keep), (inbox.Subject, inbox.Seen, inbox.Starred, inbox.GmailId));
        var moved = Assert.Single(await server.HeadersAsync("Projects", 0, 10, Ct));
        Assert.Equal(("move me", move), (moved.Subject, moved.GmailId));          // the same id in its new folder
        Assert.Empty(await server.HeadersAsync("Trash", 0, 10, Ct));
    }
}
