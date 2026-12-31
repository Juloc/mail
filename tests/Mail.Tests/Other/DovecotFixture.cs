using Mail.Data.Mailbox;
using Mail.Tests.Mailbox;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace Mail.Tests.Other;

/// <summary>
/// A Dovecot mail server in a probe container, the software most providers run: special-use marks on folders whose names say nothing, every folder under the inbox ("INBOX.Alt"), STARTTLS on 143 and a capability list
/// without IDLE. No mail ids of its own (no OBJECTID). Image pinned by its digest, ports on 127.0.0.1, a self-signed certificate (accepted by test code only), labelled <c>agent.chat=koordinator-werk</c>, removed with
/// its volumes at the end. Every name with the throwaway password is a person. Without Docker the tests skip; in CI they fail instead (TEST-01).
/// </summary>
public sealed class DovecotFixture : IAsyncLifetime
{
    public const string Image = "dovecot/dovecot:2.3.21@sha256:1c18c756f20d03867077a1b509a6e2e3008ab1eafa56377b6f2eca12dc1ba581";
    public const string Password = GreenMailFixture.Password;

    private const string Config = $$"""
        mail_home=/srv/mail/%Lu
        mail_location=sdbox:~/Mail
        mail_uid=1000
        mail_gid=1000
        first_valid_uid=1000
        last_valid_uid=1000
        protocols = imap
        passdb {
          driver = static
          args = password={{Password}}
        }
        ssl=yes
        ssl_cert=<cert.pem
        ssl_key=<key.pem
        imap_capability = IMAP4rev1 SASL-IR LOGIN-REFERRALS ID ENABLE LITERAL+ NAMESPACE UIDPLUS SPECIAL-USE MOVE UNSELECT CHILDREN LIST-STATUS
        namespace inbox {
          inbox = yes
          separator = .
          prefix = INBOX.
          mailbox Alt {
            special_use = \Archive
            auto = create
          }
          mailbox Weg {
            special_use = \Trash
            auto = create
          }
          mailbox Raus {
            special_use = \Sent
            auto = create
          }
          mailbox Halb {
            special_use = \Drafts
            auto = create
          }
          mailbox Werbemuell {
            special_use = \Junk
            auto = create
          }
        }
        listen = *
        log_path=/dev/stdout
        info_log_path=/dev/stdout
        """;

    private string? _container;
    private int _next;

    public bool Available { get; private set; }
    public string Why { get; private set; } = "";
    public int StartTlsPort { get; private set; }

    public void RequireDocker()
    {
        if (!Available && TestDbGuard.InCi(Environment.GetEnvironmentVariable("CI"))) Assert.Fail("Dovecot is not available, and in CI its tests never skip: " + Why);
        Assert.SkipUnless(Available, "Dovecot is not available: " + Why);
    }

    public async ValueTask InitializeAsync()
    {
        if (GreenMailFixture.Docker(20, "version", "--format", "{{.Server.Version}}").Code != 0) { Why = "Docker does not answer"; return; }
        var create = GreenMailFixture.Docker(600, "create", "--label", "agent.chat=koordinator-werk", "-p", "127.0.0.1::143", Image);
        if (create.Code != 0) { Why = "the Dovecot container was not made: " + create.Out; return; }
        _container = create.Out.Split('\n').Last().Trim();
        var file = Path.Combine(Path.GetTempPath(), "dovecot-" + Guid.NewGuid().ToString("N") + ".conf");
        try
        {
            await File.WriteAllTextAsync(file, Config);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var copy = GreenMailFixture.Docker(60, "cp", file, _container + ":/etc/dovecot/dovecot.conf");
            if (copy.Code != 0) { Why = "the configuration was not copied: " + copy.Out; return; }
        }
        finally { File.Delete(file); }
        var start = GreenMailFixture.Docker(60, "start", _container);
        if (start.Code != 0) { Why = "the Dovecot container did not start: " + start.Out; return; }
        StartTlsPort = int.Parse(GreenMailFixture.Docker(20, "port", _container, "143").Out.Split('\n')[0].Split(':').Last());
        var until = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var imap = await ConnectAsync("ready@example.com");
                Available = true;
                return;
            }
            catch (Exception) { await Task.Delay(500); }
        }
        Why = "Dovecot did not answer in 90 seconds";
    }

    public ValueTask DisposeAsync()
    {
        if (_container is not null) GreenMailFixture.Docker(60, "rm", "-f", "-v", _container);
        return ValueTask.CompletedTask;
    }

    /// <summary>A person of the server nobody used yet, as the account the app would store.</summary>
    public MailAccount NextAccount()
    {
        var address = $"person{Interlocked.Increment(ref _next)}@example.com";
        return new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Netz", address, "127.0.0.1", StartTlsPort, "127.0.0.1", 465, null) { Kind = AccountKind.Other, ImapSecurity = MailSecurity.StartTls };
    }

    public async Task<ImapClient> ConnectAsync(string address)
    {
        var imap = new ImapClient { ServerCertificateValidationCallback = GreenMailFixture.AcceptAll };
        try
        {
            await imap.ConnectAsync("127.0.0.1", StartTlsPort, SecureSocketOptions.StartTls);
            await imap.AuthenticateAsync(address, Password);
            return imap;
        }
        catch
        {
            imap.Dispose();
            throw;
        }
    }

    public async Task AppendAsync(string address, string subject, string messageId)
    {
        using var imap = await ConnectAsync(address);
        var message = new MimeMessage { Subject = subject, MessageId = messageId, Body = new TextPart("plain") { Text = "text " + subject } };
        message.From.Add(new MailboxAddress("Sender Name", "sender@example.com"));
        message.To.Add(MailboxAddress.Parse(address));
        await imap.Inbox.AppendAsync(new AppendRequest(message));
    }
}
