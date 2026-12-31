using System.Xml;
using System.Xml.Linq;
using Base.Web.Net;

namespace Mail.Data.Mailbox;

/// <summary>The servers found for an address; a way that was not found is empty.</summary>
public sealed record FoundServers(string ImapHost, int ImapPort, string SmtpHost, int SmtpPort)
{
    public bool Any => ImapHost.Length > 0 || SmtpHost.Length > 0;

    /// <summary>This, with what it lacks taken from <paramref name="more"/>.</summary>
    public FoundServers Or(FoundServers more) => new(
        ImapHost.Length > 0 ? ImapHost : more.ImapHost, ImapHost.Length > 0 ? ImapPort : more.ImapPort,
        SmtpHost.Length > 0 ? SmtpHost : more.SmtpHost, SmtpHost.Length > 0 ? SmtpPort : more.SmtpPort);

    public static readonly FoundServers None = new("", 993, "", 465);
}

/// <summary>Looks up the servers of a mail address, so a person rarely types them. It only proposes: the person sees them and can change them, and no password goes anywhere before that.</summary>
public interface IServerFinder
{
    Task<FoundServers> FindAsync(string address, CancellationToken ct);
}

/// <summary>
/// Asks the address's own domain: its autoconfig file (<c>autoconfig.domain</c>, then <c>/.well-known/autoconfig</c>; https only, through the outside-address check, SEC-09) and its DNS SRV records (RFC 6186 and 8314).
/// No list of a third party is asked and the address itself is not sent, only its domain. A server is taken only on an encrypted way (993 or 465, 143 or 587 with STARTTLS) and with a name the outside-address check allows.
/// </summary>
public sealed class ServerFinder : IServerFinder
{
    private const int MaxBytes = 64 * 1024;
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(8);

    public async Task<FoundServers> FindAsync(string address, CancellationToken ct)
    {
        var domain = address[(address.LastIndexOf('@') + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        if (!Outbound.CheckHost(domain, 443, new OutboundRules()).Ok || domain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))) return FoundServers.None;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Longest);
        // asked at once, so a domain without either costs one time limit; the file of the domain counts before the records
        var files = new[] { $"https://autoconfig.{domain}/mail/config-v1.1.xml", $"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml" }.Select(u => FromFileAsync(u, limit.Token)).ToArray();
        var records = FromRecordsAsync(domain, limit.Token);
        var found = FoundServers.None;
        foreach (var file in files) found = found.Or(await file);
        found = found.Or(await records);
        ct.ThrowIfCancellationRequested();
        return found;
    }

    private static async Task<FoundServers> FromFileAsync(string url, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient(Outbound.CreateHandler(new OutboundRules(Ports: new HashSet<int> { 443 })), disposeHandler: true) { MaxResponseContentBufferSize = MaxBytes };
            return Read(await client.GetByteArrayAsync(url, ct));
        }
        // no such name, no file, refused by the rules, too large, too slow: nothing found here
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { return FoundServers.None; }
    }

    /// <summary>What an autoconfig file names (the format of Thunderbird). Public for the tests.</summary>
    public static FoundServers Read(byte[] xml)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes });
            var file = XDocument.Load(reader);
            (string Host, int Port) First(string element, string type) => file.Descendants(element)
                .Where(s => (string?)s.Attribute("type") == type)
                .Select(s => (Host: ((string?)s.Element("hostname") ?? "").Trim(), Port: int.TryParse((string?)s.Element("port"), out var p) ? p : 0, Socket: ((string?)s.Element("socketType") ?? "").Trim()))
                .Where(s => Fits(s.Host, s.Port, s.Socket, type == "imap")).Select(s => (s.Host.ToLowerInvariant(), s.Port)).FirstOrDefault();
            var (imap, smtp) = (First("incomingServer", "imap"), First("outgoingServer", "smtp"));
            return new FoundServers(imap.Host ?? "", imap.Host is null ? 993 : imap.Port, smtp.Host ?? "", smtp.Host is null ? 465 : smtp.Port);
        }
        catch (XmlException) { return FoundServers.None; }
    }

    private static bool Fits(string host, int port, string socket, bool incoming) =>
        (incoming ? (socket, port) is ("SSL", 993) or ("STARTTLS", 143) : (socket, port) is ("SSL", 465) or ("STARTTLS", 587)) && Outbound.CheckHost(host, port, new OutboundRules()).Ok;

    private static async Task<FoundServers> FromRecordsAsync(string domain, CancellationToken ct)
    {
        async Task<string> Named(string service, int port)
        {
            var best = (await DnsSrv.LookupAsync(service + "._tcp." + domain, ct)).Where(r => r.Port == port && Outbound.CheckHost(r.Target, r.Port, new OutboundRules()).Ok)
                .OrderBy(r => r.Priority).ThenByDescending(r => r.Weight).FirstOrDefault();
            return best is null ? "" : best.Target.ToLowerInvariant();
        }
        // encrypted from the first byte before STARTTLS
        var (imaps, imap, submissions, submission) = (Named("_imaps", 993), Named("_imap", 143), Named("_submissions", 465), Named("_submission", 587));
        await Task.WhenAll(imaps, imap, submissions, submission);
        var (incoming, incomingPort) = (await imaps).Length > 0 ? (await imaps, 993) : (await imap, 143);
        var (outgoing, outgoingPort) = (await submissions).Length > 0 ? (await submissions, 465) : (await submission, 587);
        return new FoundServers(incoming, incoming.Length > 0 ? incomingPort : 993, outgoing, outgoing.Length > 0 ? outgoingPort : 465);
    }
}
