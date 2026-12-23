using Base.Web.Net;

namespace Mail.Integrations;

/// <summary>
/// The one-click request of RFC 8058 to the address a mail names, through base's <see cref="Outbound"/>: https only, only a public address, no redirect followed, no cookie, no proxy. Anything but a 2xx answer is "no".
/// The answer's body is never read. A test puts its own handler in.
/// </summary>
public sealed class UnsubscribePost(Func<HttpMessageHandler>? handler = null)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly OutboundRules Rules = new();

    public async Task<bool> SendAsync(Uri address, CancellationToken ct)
    {
        if (address.Scheme != Uri.UriSchemeHttps || !Outbound.CheckAddress(address.AbsoluteUri, Rules).Ok) return false;
        using var client = new HttpClient(handler?.Invoke() ?? Outbound.CreateHandler(Rules)) { Timeout = Limit };
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]) };
        try
        {
            using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return answer.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }
}
