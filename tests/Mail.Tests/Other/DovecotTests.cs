using Mail.Data.Mailbox;
using Mail.Tests.Mailbox;

namespace Mail.Tests.Other;

/// <summary>A mailbox at another server, against Dovecot: STARTTLS, folders by their marks, no IDLE, no mail ids.</summary>
public sealed class DovecotTests(DovecotFixture dovecot) : IClassFixture<DovecotFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<MailKitServer> OpenAsync(MailAccount account) => MailKitServer.ConnectAsync(account, DovecotFixture.Password, GreenMailFixture.Options, Ct);

    [Fact]
    public async Task Folders_under_the_inbox_get_their_parts_from_the_marks_of_the_server()
    {
        dovecot.RequireDocker();
        await using var server = await OpenAsync(dovecot.NextAccount());

        var roles = await server.RolesAsync(Ct);

        Assert.False(server.IsGmail);
        Assert.Equal("inbox", roles["INBOX"]);
        Assert.Equal(("archive", "trash", "sent", "drafts", "junk"), (roles["INBOX.Alt"], roles["INBOX.Weg"], roles["INBOX.Raus"], roles["INBOX.Halb"], roles["INBOX.Werbemuell"]));
    }

    [Fact]
    public async Task A_server_without_IDLE_is_told_as_such_so_the_inbox_is_asked_in_turns()
    {
        dovecot.RequireDocker();
        await using var server = await OpenAsync(dovecot.NextAccount());

        var e = await Assert.ThrowsAsync<MailServerException>(() => server.WaitForChangeAsync("INBOX", TimeSpan.FromSeconds(30), Ct));

        Assert.Equal("mail.idle_unsupported", e.Code);
    }

    [Fact]
    public async Task A_mail_keeps_its_made_id_when_it_is_moved_and_replies_share_a_conversation()
    {
        dovecot.RequireDocker();
        var account = dovecot.NextAccount();
        await dovecot.AppendAsync(account.Address, "first", "root@example.com");
        await using var server = await OpenAsync(account);
        var first = Assert.Single(await server.HeadersAsync("INBOX", 0, 10, Ct));
        Assert.StartsWith("x", first.GmailId);

        await server.MoveAsync("INBOX", (await server.FindAsync("INBOX", [first.GmailId], Ct))[first.GmailId], "INBOX.Alt", Ct);

        var there = Assert.Single((await server.FindAsync("INBOX.Alt", [first.GmailId], Ct))[first.GmailId]);
        var moved = Assert.Single(await server.HeadersOfAsync("INBOX.Alt", [there], Ct));
        Assert.Equal((first.GmailId, first.ThreadId), (moved.GmailId, moved.ThreadId));
        Assert.Empty(await server.FindAsync("INBOX", [first.GmailId], Ct));
        // a mail the copy does not know the place of is looked for in the folders one after another
        var read = Assert.Single(await server.ReadThreadAsync([new ThreadRef("", 0, first.GmailId)], Ct));
        Assert.Equal(("INBOX.Alt", "first"), (read.Header.FolderId, read.Header.Subject));
    }

    [Fact]
    public async Task The_certificate_is_checked_also_after_STARTTLS()
    {
        dovecot.RequireDocker();
        var account = dovecot.NextAccount();

        var e = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(account, DovecotFixture.Password, new MailServerOptions(null, GreenMailFixture.OutboundRules), Ct));

        Assert.Equal(("mail.tls_failed", "certificate"), (e.Code, ConnectionFault.Of(e)));
    }
}
