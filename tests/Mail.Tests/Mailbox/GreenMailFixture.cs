using System.Diagnostics;
using System.Net.Security;
using Mail.Data.Mailbox;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Mail.Tests.Mailbox;

/// <summary>
/// A GreenMail mail server in a probe container (image greenmail/standalone, IMAPS and SMTPS on random ports of 127.0.0.1, labelled <c>agent.chat=koordinator-werk</c>), started once for a test class and removed with its volumes at the end.
/// Without Docker <see cref="Available"/> is false and the tests skip. GreenMail's certificate is self-signed: <see cref="Options"/> accepts it, and only test code has that option (the app has no setting for it).
/// The people <c>user1@example.com</c> to <c>userN@example.com</c> exist with one throwaway password; each test takes its own through <see cref="NextAccount"/>.
/// </summary>
public sealed class GreenMailFixture : IAsyncLifetime
{
    public const string Image = "greenmail/standalone:2.1.18";
    public const string Password = "throwaway-test-password";
    private const int Users = 60;

    private string? _container;
    private int _next;

    public bool Available { get; private set; }
    public string Why { get; private set; } = "";
    public int ImapPort { get; private set; }
    public int SmtpPort { get; private set; }

    public static readonly RemoteCertificateValidationCallback AcceptAll = (_, _, _, _) => true;
    /// <summary>What the check of the outside address lets through for a test: GreenMail on this machine (the app itself allows public names only).</summary>
    public static readonly Base.Web.Net.OutboundRules OutboundRules = new(AllowPrivate: true, AllowLiterals: true, AllowLocalNames: true);
    public static MailServerOptions Options => new(AcceptAll, OutboundRules);

    public void RequireDocker() => Assert.SkipUnless(Available, "GreenMail is not available: " + Why);

    internal static (int Code, string Out) Docker(int seconds, params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(seconds * 1000)) { p.Kill(true); return (-1, "docker timed out"); }
            return (p.ExitCode, output.Result.Trim() + (p.ExitCode == 0 ? "" : " " + error.Result.Trim()));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, e.Message); }
    }

    public async ValueTask InitializeAsync()
    {
        var version = Docker(20, "version", "--format", "{{.Server.Version}}");
        if (version.Code != 0) { Why = "Docker does not answer"; return; }
        var users = string.Join(',', Enumerable.Range(1, Users).Select(i => $"user{i}:{Password}@example.com"));
        var run = Docker(600, "run", "-d", "--label", "agent.chat=koordinator-werk", "-e",
            $"GREENMAIL_OPTS=-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.users.login=email -Dgreenmail.users={users}",
            "-p", "127.0.0.1::3993", "-p", "127.0.0.1::3465", Image);
        if (run.Code != 0) { Why = "the GreenMail container did not start: " + run.Out; return; }
        _container = run.Out.Split('\n').Last().Trim();
        ImapPort = PortOf("3993");
        SmtpPort = PortOf("3465");
        // ready when the IMAPS door answers a TLS handshake and a login
        var until = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var imap = new ImapClient { ServerCertificateValidationCallback = AcceptAll };
                await imap.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.SslOnConnect);
                await imap.AuthenticateAsync("user1@example.com", Password);
                Available = true;
                return;
            }
            catch (Exception) { await Task.Delay(500); }
        }
        Why = "GreenMail did not answer in 90 seconds";
    }

    private int PortOf(string container) => int.Parse(Docker(20, "port", _container!, container).Out.Split('\n')[0].Split(':').Last());

    public ValueTask DisposeAsync()
    {
        // only the container this fixture started, with its anonymous volumes (lesson of 2.0)
        if (_container is not null) Docker(60, "rm", "-f", "-v", _container);
        return ValueTask.CompletedTask;
    }

    /// <summary>A person of the server nobody used yet, as the account the app would store.</summary>
    public MailAccount NextAccount()
    {
        var n = Interlocked.Increment(ref _next);
        Assert.True(n <= Users, "the fixture has no more made-up people");
        return new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Privat", $"user{n}@example.com", "127.0.0.1", ImapPort, "127.0.0.1", SmtpPort, null);
    }

    /// <summary>Puts a mail into the person's inbox the way a sender would (SMTPS), and returns its Message-Id.</summary>
    public async Task<string> DeliverAsync(MailAccount to, string subject, string text, string from = "sender@example.com", params (string Name, byte[] Data)[] files)
    {
        var message = new MimeMessage();
        message.From.Add(from.Contains('<') ? MailboxAddress.Parse(from) : new MailboxAddress("Sender Name", from));
        message.To.Add(MailboxAddress.Parse(to.Address));
        message.Subject = subject;
        var body = new BodyBuilder { TextBody = text };
        foreach (var (name, data) in files) body.Attachments.Add(name, data, ContentType.Parse("application/octet-stream"));
        message.Body = body.ToMessageBody();
        using var smtp = new SmtpClient { ServerCertificateValidationCallback = AcceptAll };
        await smtp.ConnectAsync("127.0.0.1", SmtpPort, SecureSocketOptions.SslOnConnect);
        await smtp.SendAsync(new MailKit.SendRequest(message));
        await smtp.DisconnectAsync(true);
        return message.MessageId ?? throw new InvalidOperationException("The test mail has no Message-Id.");
    }

    /// <summary>Delivers a mail of a mailing list: it has the header List-Unsubscribe.</summary>
    public async Task DeliverListAsync(MailAccount to, string subject)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Shop", "shop@example.com"));
        message.To.Add(MailboxAddress.Parse(to.Address));
        message.Subject = subject;
        message.Headers.Add("List-Unsubscribe", "<mailto:leave@example.com>");
        message.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        message.Headers.Add("Authentication-Results", "mx.google.com; dkim=fail header.i=@example.com");
        message.Headers.Add("Authentication-Results", "mx.google.com; dkim=pass header.i=@example.com");
        message.Body = new TextPart("plain") { Text = "made-up offers" };
        using var smtp = new SmtpClient { ServerCertificateValidationCallback = AcceptAll };
        await smtp.ConnectAsync("127.0.0.1", SmtpPort, SecureSocketOptions.SslOnConnect);
        await smtp.SendAsync(new MailKit.SendRequest(message));
        await smtp.DisconnectAsync(true);
    }

    /// <summary>Puts the mail with this subject into the inbox a second time, as it is: a real copy with the same head and size.</summary>
    public async Task CopyInInboxAsync(MailAccount account, string subject)
    {
        using var imap = new ImapClient { ServerCertificateValidationCallback = AcceptAll };
        await imap.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.SslOnConnect);
        await imap.AuthenticateAsync(account.Address, Password);
        await imap.Inbox.OpenAsync(MailKit.FolderAccess.ReadWrite);
        var found = await imap.Inbox.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(subject));
        await imap.Inbox.CopyToAsync(found, new MailKit.CopyRequest(imap.Inbox));
        await imap.DisconnectAsync(true);
    }

    /// <summary>Makes folders (a fresh GreenMail user has only the inbox).</summary>
    public async Task CreateFoldersAsync(MailAccount account, params string[] names)
    {
        using var imap = new ImapClient { ServerCertificateValidationCallback = AcceptAll };
        await imap.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.SslOnConnect);
        await imap.AuthenticateAsync(account.Address, Password);
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        foreach (var name in names) await root.CreateAsync(name, true);
        await imap.DisconnectAsync(true);
    }

    /// <summary>Makes the folder anew under the same name and puts these subjects into it in this order: the numbers start again and the server gives another UIDVALIDITY (RFC 9051, 2.3.1.1).</summary>
    public async Task RemakeFolderAsync(MailAccount account, string name, params string[] subjects)
    {
        using var imap = new ImapClient { ServerCertificateValidationCallback = AcceptAll };
        await imap.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.SslOnConnect);
        await imap.AuthenticateAsync(account.Address, Password);
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        if ((await root.GetSubfoldersAsync(false)).FirstOrDefault(f => f.FullName == name) is { } old) await old.DeleteAsync();
        var folder = await root.CreateAsync(name, true) ?? throw new InvalidOperationException("The folder was not made.");
        foreach (var subject in subjects)
        {
            var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = "text " + subject } };
            message.From.Add(new MailboxAddress("Sender Name", "sender@example.com"));
            message.To.Add(MailboxAddress.Parse(account.Address));
            await folder.AppendAsync(new MailKit.AppendRequest(message));
        }
        await imap.DisconnectAsync(true);
    }

    public Task<MailKitServer> OpenAsync(MailAccount account) => MailKitServer.ConnectAsync(account, Password, Options, CancellationToken.None);
}

/// <summary>One GreenMail container for all tests of the mailbox (the classes of the collection run one after another).</summary>
[CollectionDefinition(Name)]
public sealed class GreenMailCollection : ICollectionFixture<GreenMailFixture>
{
    public const string Name = "greenmail";
}
