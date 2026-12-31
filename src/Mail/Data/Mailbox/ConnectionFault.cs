using System.Net.Sockets;
using Base.Web.Net;
using MailKit.Security;

namespace Mail.Data.Mailbox;

/// <summary>
/// What kept a connection from being made, as one word, for "Prüfen" of a mailbox at another server: <c>auth_failed</c> (name or password), <c>server_unknown</c> (no such server name), <c>server_refused</c> (the name leads inward,
/// SEC-09), <c>port</c> (nothing answers there), <c>no_starttls</c>, <c>tls_failed</c> (the encryption does not come about), <c>certificate</c>, <c>network</c> and <c>failed</c>. Read from the causes of the exception, never from a server's words.
/// </summary>
public static class ConnectionFault
{
    public static string Of(MailServerException e)
    {
        if (e.Code.EndsWith("auth_failed", StringComparison.Ordinal)) return "auth_failed";
        for (var x = e.InnerException; x is not null; x = x.InnerException)
            switch (x)
            {
                case OutboundRefusedException refused: return refused.Code == "outbound.unresolved" ? "server_unknown" : "server_refused";
                case SslHandshakeException handshake: return handshake.ServerCertificate is null ? "tls_failed" : "certificate";
                case NotSupportedException: return "no_starttls";
                case SocketException socket:
                    return socket.SocketErrorCode switch
                    {
                        SocketError.HostNotFound or SocketError.NoData => "server_unknown",
                        SocketError.ConnectionRefused or SocketError.TimedOut => "port",
                        _ => "network",
                    };
                case TimeoutException: return "port";
            }
        return e.Code.EndsWith("tls_failed", StringComparison.Ordinal) ? "tls_failed" : e.Code.EndsWith("unreachable", StringComparison.Ordinal) ? "network" : "failed";
    }
}
