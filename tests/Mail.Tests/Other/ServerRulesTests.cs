using System.Net;
using System.Net.Sockets;
using System.Text;
using Mail.Data.Mailbox;
using MailKit;

namespace Mail.Tests.Other;

/// <summary>What is worked out without a server: the parts of folders, the sign-in a stored password may go to, and what an autoconfig file or a DNS answer names.</summary>
public sealed class ServerRulesTests
{
    private static (string, string, FolderAttributes) Folder(string fullName, FolderAttributes attributes = FolderAttributes.None) => (fullName, fullName[(fullName.LastIndexOf('/') + 1)..], attributes);

    [Fact]
    public void On_another_server_the_usual_German_and_English_names_count_at_the_top_only_and_a_chosen_folder_wins()
    {
        (string, string, FolderAttributes)[] folders = [Folder("INBOX"), Folder("Gesendete Objekte"), Folder("Entwürfe"), Folder("Gelöschte Objekte"), Folder("Archiv"), Folder("Spamverdacht"),
            Folder("Projekte/Archive"), Folder("Projekte/Trash"), Folder("Wichtig"), Folder("All Mail"), Folder("Ablage")];

        var roles = MailKitServer.RolesOf(folders);

        Assert.Equal(("sent", "drafts", "trash", "archive", "junk"), (roles["Gesendete Objekte"], roles["Entwürfe"], roles["Gelöschte Objekte"], roles["Archiv"], roles["Spamverdacht"]));
        Assert.All(new[] { "Projekte/Archive", "Projekte/Trash", "Wichtig", "All Mail", "Ablage" }, f => Assert.Equal("label", roles[f]));

        var chosen = MailKitServer.RolesOf(folders, chosen: new FolderChoice(Archive: "Ablage", Trash: "Projekte/Trash", Sent: "no such folder"));
        Assert.Equal(("archive", "label"), (chosen["Ablage"], chosen["Archiv"]));
        Assert.Equal(("trash", "label"), (chosen["Projekte/Trash"], chosen["Gelöschte Objekte"]));
        Assert.Equal("sent", chosen["Gesendete Objekte"]);
    }

    [Fact]
    public void On_Gmail_nothing_is_chosen_and_no_folder_is_the_archive()
    {
        (string, string, FolderAttributes)[] folders = [Folder("INBOX"), Folder("Archive", FolderAttributes.Archive), Folder("Archiv")];

        var roles = MailKitServer.RolesOf(folders, gmail: true, new FolderChoice(Trash: "Archiv"));

        Assert.Equal(("label", "label"), (roles["Archive"], roles["Archiv"]));
    }

    [Fact]
    public void A_stored_password_goes_only_to_the_servers_it_was_typed_for()
    {
        var stored = new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Netz", "me@example.com", "imap.example.com", 993, "smtp.example.com", 465, null) { Kind = AccountKind.Other };

        Assert.True(stored.SameSignIn(stored with { Name = "new name", ImapHost = "IMAP.example.com" }));
        Assert.False(stored.SameSignIn(stored with { ImapHost = "imap.example.org" }));
        Assert.False(stored.SameSignIn(stored with { SmtpHost = "smtp.example.org" }));
        Assert.False(stored.SameSignIn(stored with { ImapPort = 143, ImapSecurity = MailSecurity.StartTls }));
        Assert.False(stored.SameSignIn(stored with { UserName = "somebody" }));
    }

    [Fact]
    public void An_autoconfig_file_names_only_encrypted_ways_to_public_names()
    {
        byte[] File(string incoming) => Encoding.UTF8.GetBytes($"""
            <?xml version="1.0"?>
            <clientConfig version="1.1"><emailProvider id="example.com">
              <incomingServer type="pop3"><hostname>pop.example.com</hostname><port>995</port><socketType>SSL</socketType></incomingServer>
              {incoming}
              <outgoingServer type="smtp"><hostname>smtp.example.com</hostname><port>587</port><socketType>STARTTLS</socketType></outgoingServer>
            </emailProvider></clientConfig>
            """);
        string Incoming(string host, int port, string socket) => $"<incomingServer type=\"imap\"><hostname>{host}</hostname><port>{port}</port><socketType>{socket}</socketType></incomingServer>";

        Assert.Equal(new FoundServers("imap.example.com", 993, "smtp.example.com", 587), ServerFinder.Read(File(Incoming("imap.example.com", 993, "SSL"))));
        Assert.Equal("", ServerFinder.Read(File(Incoming("imap.example.com", 143, "plain"))).ImapHost);
        Assert.Equal("", ServerFinder.Read(File(Incoming("192.0.2.7", 993, "SSL"))).ImapHost);          // a number, not a name
        Assert.Equal("", ServerFinder.Read(File(Incoming("localhost", 993, "SSL"))).ImapHost);
        Assert.Equal(FoundServers.None, ServerFinder.Read(Encoding.UTF8.GetBytes("<!DOCTYPE x [<!ENTITY y SYSTEM \"file:///etc/passwd\">]><clientConfig>&y;</clientConfig>")));
        Assert.Equal(FoundServers.None, ServerFinder.Read(Encoding.UTF8.GetBytes("not a file")));
    }

    [Fact]
    public async Task A_server_without_STARTTLS_never_gets_the_password()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var heard = new List<string>();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("* OK ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                heard.Add(line);
                var tag = line.Split(' ')[0];
                if (line.EndsWith("CAPABILITY", StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("* CAPABILITY IMAP4rev1 AUTH=PLAIN");
                await writer.WriteLineAsync(tag + " OK done");
            }
        }, ct);
        var account = new MailAccount(Guid.NewGuid(), Guid.NewGuid(), "Netz", "me@example.com", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "127.0.0.1", 587, null) { Kind = AccountKind.Other, ImapSecurity = MailSecurity.StartTls };

        var e = await Assert.ThrowsAsync<MailServerException>(() => MailKitServer.ConnectAsync(account, "throwaway-secret", new MailServerOptions(null, new Base.Web.Net.OutboundRules(AllowPrivate: true, AllowLiterals: true)), ct));
        await server;

        Assert.Equal(("mail.tls_failed", "no_starttls"), (e.Code, ConnectionFault.Of(e)));
        Assert.DoesNotContain(heard, l => l.Contains("LOGIN", StringComparison.OrdinalIgnoreCase) || l.Contains("AUTHENTICATE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_DNS_answer_gives_its_records_and_a_broken_one_gives_none()
    {
        var question = DnsSrv.Question(0x1234, "_imaps._tcp.example.com")!;
        // the answer: the question again, then one SRV record whose owner points back at the question and whose target ends in a pointer to "example.com"
        var zone = 12 + 1 + "_imaps".Length + 1 + "_tcp".Length;
        byte[] record = [0xc0, 12, 0, 33, 0, 1, 0, 0, 0, 60, 0, 13, 0, 5, 0, 1, 0x03, 0xe1, 4, (byte)'m', (byte)'a', (byte)'i', (byte)'l', 0xc0, (byte)zone];
        byte[] reply = [.. question, .. record];
        (reply[2], reply[3], reply[7]) = (0x81, 0x80, 1);

        Assert.Equal([new SrvRecord(5, 1, 993, "mail.example.com")], DnsSrv.Read(reply, question));
        Assert.Empty(DnsSrv.Read(reply[..^3], question));          // cut off
        Assert.Empty(DnsSrv.Read(reply, DnsSrv.Question(0x1235, "_imaps._tcp.example.com")!));          // another question
        byte[] loop = [.. reply];
        loop[^1] = (byte)(reply.Length - 2);          // a name that points at itself
        Assert.Empty(DnsSrv.Read(loop, question));
        Assert.Null(DnsSrv.Question(1, "a..b"));
    }
}
