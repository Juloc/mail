using System.Text;
using Mail.Data.Mailbox;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Mail.Tests.Mailbox;

/// <summary>
/// The reading of a mail against a real server (GreenMail): text, HTML, the picture it shows and two files, and nothing of the files is fetched. GreenMail has no lasting mail ids, so here the mail is read by its number
/// (<see cref="MailKitServer.ReadAtAsync"/>, what the page does once it has found a mail by id), and the read by id finds nothing: a number is never taken for an id.
/// </summary>
[Collection(GreenMailCollection.Name)]
public sealed class ReadThreadTests(GreenMailFixture gm)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task A_mail_is_read_without_its_attachments_and_stays_unread()
    {
        gm.RequireDocker();
        var account = gm.NextAccount();
        var message = new MimeMessage { Subject = "Plan" };
        message.From.Add(new MailboxAddress("Sender Name", "sender@example.com"));
        message.To.Add(MailboxAddress.Parse(account.Address));
        message.Cc.Add(MailboxAddress.Parse("cleo@example.com"));
        var builder = new BodyBuilder { TextBody = "Grüße, siehe Bild.", HtmlBody = "<p>Grüße <img src=\"cid:logo@example.com\"></p>" };
        var logo = builder.LinkedResources.Add("logo.png", [137, 80, 78, 71], new ContentType("image", "png"));
        logo.ContentId = "logo@example.com";
        builder.Attachments.Add("report.pdf", Encoding.ASCII.GetBytes(new string('p', 4000)), new ContentType("application", "pdf"));
        builder.Attachments.Add("notes.txt", Encoding.ASCII.GetBytes("made-up notes"), new ContentType("text", "plain"));
        message.Body = builder.ToMessageBody();
        using (var smtp = new SmtpClient { ServerCertificateValidationCallback = GreenMailFixture.AcceptAll })
        {
            await smtp.ConnectAsync("127.0.0.1", gm.SmtpPort, SecureSocketOptions.SslOnConnect, Ct);
            await smtp.SendAsync(new SendRequest(message), Ct);
            await smtp.DisconnectAsync(true, Ct);
        }

        using var log = new MemoryStream();
        var options = GreenMailFixture.Options with { Protocol = new ProtocolLogger(log, leaveOpen: true) };
        await using var server = await MailKitServer.ConnectAsync(account, GreenMailFixture.Password, options, Ct);
        var uid = (await server.HeadersAsync("INBOX", 0, 10, Ct)).Single().Uid;
        log.SetLength(0);

        var mail = await server.ReadAtAsync("INBOX", uid, Ct);
        Assert.NotNull(mail);
        Assert.Contains("Grüße, siehe Bild.", mail.Text);
        Assert.Contains("cid:logo@example.com", mail.Html);
        Assert.Equal([account.Address], mail.To);
        Assert.Equal(["cleo@example.com"], mail.Cc);
        var picture = Assert.Single(mail.Pictures);
        Assert.Equal([137, 80, 78, 71], picture.Data);
        Assert.Equal("image/png", picture.ContentType);
        var files = mail.Files.Where(f => !f.Inline).ToList();
        Assert.Equal(["report.pdf", "notes.txt"], files.Select(f => f.Name));
        Assert.InRange(files[0].Size, 3500, 4500);
        Assert.Single(mail.Files, f => f.Inline);

        var asked = Encoding.ASCII.GetString(log.ToArray());
        Assert.Contains("BODYSTRUCTURE", asked);
        Assert.DoesNotContain("BODY.PEEK[]", asked);
        Assert.All(files, f =>
        {
            Assert.DoesNotContain($"BODY.PEEK[{f.PartId}]", asked);
            Assert.DoesNotContain($"BODY.PEEK[{f.PartId}.", asked);
        });
        Assert.False((await server.HeadersAsync("INBOX", 0, 10, Ct)).Single().Seen);

        // a number is never taken for an id: this server gives none, so the read by id finds nothing
        Assert.Empty(await server.ReadThreadAsync([new ThreadRef("INBOX", uid, "12345")], Ct));
        Assert.Null(await server.FileAsync(new ThreadRef("INBOX", uid, "12345"), files[0].PartId, Ct));
    }

    /// <summary>Sends the message to the account and reads it back by its number; the protocol of the read is returned with it.</summary>
    private async Task<(ThreadMail Mail, string Asked)> ReadBackAsync(MimeMessage message)
    {
        var account = gm.NextAccount();
        message.From.Add(new MailboxAddress("Sender Name", "sender@example.com"));
        message.To.Add(MailboxAddress.Parse(account.Address));
        using (var smtp = new SmtpClient { ServerCertificateValidationCallback = GreenMailFixture.AcceptAll })
        {
            await smtp.ConnectAsync("127.0.0.1", gm.SmtpPort, SecureSocketOptions.SslOnConnect, Ct);
            await smtp.SendAsync(new SendRequest(message), Ct);
            await smtp.DisconnectAsync(true, Ct);
        }
        using var log = new MemoryStream();
        var options = GreenMailFixture.Options with { Protocol = new ProtocolLogger(log, leaveOpen: true) };
        await using var server = await MailKitServer.ConnectAsync(account, GreenMailFixture.Password, options, Ct);
        var uid = (await server.HeadersAsync("INBOX", 0, 10, Ct)).Single().Uid;
        log.SetLength(0);
        var mail = await server.ReadAtAsync("INBOX", uid, Ct);
        Assert.NotNull(mail);
        return (mail, Encoding.ASCII.GetString(log.ToArray()));
    }

    private static MimeMessage WithInlinePictures(int count, string? text)
    {
        var builder = new BodyBuilder { TextBody = text };
        var html = new StringBuilder("<p>pictures</p>");
        for (var i = 0; i < count; i++)
        {
            var picture = builder.LinkedResources.Add($"p{i}.png", [137, 80, (byte)(i % 256)], new ContentType("image", "png"));
            picture.ContentId = $"p{i}@example.com";
            html.Append($"<img src=\"cid:p{i}@example.com\">");
        }
        builder.HtmlBody = html.ToString();
        return new MimeMessage { Subject = "Pictures", Body = builder.ToMessageBody() };
    }

    /// <summary>The related multipart lies inside an alternative (with a text part) or is the mail itself (without).</summary>
    [Theory]
    [InlineData("see the pictures")]
    [InlineData(null)]
    public async Task At_most_thirty_pictures_are_read_and_those_that_lie_together_in_one_command(string? text)
    {
        gm.RequireDocker();
        var (mail, asked) = await ReadBackAsync(WithInlinePictures(40, text));

        Assert.False(mail.TooBig);
        Assert.Equal(30, mail.Pictures.Count);
        Assert.All(mail.Pictures.Select((p, i) => (p, i)), x =>
        {
            Assert.Equal($"p{x.i}@example.com", x.p.ContentId);
            Assert.Equal([137, 80, (byte)x.i], x.p.Data);
        });
        // the text, the HTML and once for all the pictures
        var commands = asked.Split('\n').Count(l => l.StartsWith("C: ", StringComparison.Ordinal) && l.Contains("BODY.PEEK[", StringComparison.Ordinal));
        Assert.InRange(commands, 1, text is null ? 2 : 3);
    }

    [Fact]
    public async Task A_mail_of_a_thousand_parts_or_nested_too_deeply_counts_as_too_big()
    {
        gm.RequireDocker();
        var (many, asked) = await ReadBackAsync(WithInlinePictures(1000, "text"));
        Assert.True(many.TooBig);
        Assert.Empty(many.Pictures);
        Assert.Empty(many.Files);
        Assert.Null(many.Html);
        Assert.DoesNotContain("BODY.PEEK[", asked);

        MimeEntity inner = new TextPart("plain") { Text = "deep inside" };
        for (var i = 0; i < 40; i++) inner = new Multipart("mixed") { inner };
        var (deep, _) = await ReadBackAsync(new MimeMessage { Subject = "Deep", Body = inner });
        Assert.True(deep.TooBig);
        Assert.Null(deep.Text);
    }
}
