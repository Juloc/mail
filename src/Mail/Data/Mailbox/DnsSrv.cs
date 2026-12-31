using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Mail.Data.Mailbox;

/// <summary>One SRV record: where a service of a domain is (RFC 2782).</summary>
public sealed record SrvRecord(int Priority, int Weight, int Port, string Target);

/// <summary>
/// The one question .NET has no call for: the SRV records of a name, asked of the system's own name server over UDP. Only reading: an answer that is not for the question, is cut off or cannot be read is no answer.
/// What it names is never trusted: it goes through the outside-address check like a name a person typed.
/// </summary>
public static class DnsSrv
{
    private const ushort Srv = 33, Internet = 1;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

    public static async Task<IReadOnlyList<SrvRecord>> LookupAsync(string name, CancellationToken ct)
    {
        if (Server() is not { } server) return [];
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        if (Question(id, name) is not { } question) return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        try
        {
            using var udp = new UdpClient(server.AddressFamily);
            udp.Connect(server, 53);
            await udp.SendAsync(question, limit.Token);
            return Read((await udp.ReceiveAsync(limit.Token)).Buffer, question);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return []; }
    }

    private static IPAddress? Server()
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/resolv.conf"))
                if (line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is ["nameserver", var address, ..] && IPAddress.TryParse(address, out var ip)) return ip;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The query: a header with one question, recursion wanted. Null for a name that cannot be asked.</summary>
    public static byte[]? Question(ushort id, string name)
    {
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            if (label.Length is 0 or > 63 || label.Any(c => c is < '!' or > '~')) return null;
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }
        bytes.AddRange([0, 0, (byte)Srv, 0, (byte)Internet]);
        return name.Length > 253 ? null : [.. bytes];
    }

    /// <summary>The SRV records of the answer to <paramref name="question"/>. Public for the tests.</summary>
    public static IReadOnlyList<SrvRecord> Read(byte[] reply, byte[] question)
    {
        var found = new List<SrvRecord>();
        try
        {
            // the same id, an answer, not cut off, no error, and the question that was asked
            if (reply.Length < question.Length || reply[0] != question[0] || reply[1] != question[1] || (reply[2] & 0x82) != 0x80 || (reply[3] & 0x0f) != 0) return [];
            if (!Encoding.ASCII.GetString(reply, 12, question.Length - 12).Equals(Encoding.ASCII.GetString(question, 12, question.Length - 12), StringComparison.OrdinalIgnoreCase)) return [];
            var answers = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6));
            var at = question.Length;
            for (var i = 0; i < answers && i < 32; i++)
            {
                Name(reply, ref at);
                var type = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at));
                var length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at + 8));
                at += 10;
                if (type == Srv)
                {
                    var target = at + 6;
                    var host = Name(reply, ref target);
                    // a target of "." says that the service is not offered
                    if (host.Length > 0)
                        found.Add(new SrvRecord(BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at)), BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at + 2)), BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at + 4)), host));
                }
                at += length;
            }
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidDataException) { return []; }
        return found;
    }

    // a name at this place, following the pointers of compression (only backwards, so there is no circle); "at" goes past it
    private static string Name(byte[] reply, ref int at)
    {
        var labels = new StringBuilder();
        var here = at;
        var moved = false;
        while (true)
        {
            var length = reply[here];
            if ((length & 0xc0) == 0xc0)
            {
                var to = ((length & 0x3f) << 8) | reply[here + 1];
                if (to >= here) throw new InvalidDataException("A name points forward.");
                if (!moved) at = here + 2;
                (here, moved) = (to, true);
                continue;
            }
            here++;
            if (length == 0) break;
            if (labels.Length > 0) labels.Append('.');
            labels.Append(Encoding.ASCII.GetString(reply, here, length));
            here += length;
            if (labels.Length > 253) throw new InvalidDataException("A name is too long.");
        }
        if (!moved) at = here;
        return labels.ToString();
    }
}
