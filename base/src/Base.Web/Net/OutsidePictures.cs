using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Base.Accounts;
using Base.Web.Files;

namespace Base.Web.Net;

/// <summary>A picture fetched from outside: its bytes and the type the bytes themselves say (never what the server said).</summary>
public sealed record OutsidePicture(byte[] Data, string Type);

/// <summary>Fetches pictures a stranger's document names (an HTML mail), so that the app can put them into the document itself and the person's browser never talks to the stranger's server (decision 1000).</summary>
public interface IOutsidePictures
{
    /// <summary>
    /// Fetches the addresses (the first <see cref="OutsidePictures.MaxPictures"/> distinct ones) until all are done or <paramref name="ct"/> is cancelled; it never throws for that, it returns what it has.
    /// An address in the result with a null value was asked for and gave no picture (refused, too big, too slow, no picture); an address that is not in it was not finished.
    /// <paramref name="totalBytes"/>: what may be read for all of them together.
    /// </summary>
    Task<IReadOnlyDictionary<string, OutsidePicture?>> FetchAsync(IReadOnlyList<string> addresses, long totalBytes, CancellationToken ct);
}

/// <summary>
/// The one fetcher of pictures from outside (decision 1000, SEC-09). Only <c>https</c> (an <c>http</c> or <c>//</c> address is tried as https), port 443, names only, public addresses only, judged on the address the socket
/// connects to (<see cref="Outbound"/> with <see cref="OutboundRules.BlockOwn"/>). At most <see cref="MaxRedirects"/> redirects, followed by hand, each checked like the first address. Never this app itself:
/// no name under its own domain and no address its own public name leads to (the setting <c>site.address</c>, <see cref="PasskeySite"/>; when the app has no public address set, nothing extra is refused; when it is set and
/// its name cannot be looked up, nothing is fetched). Only PNG, JPEG, GIF and WebP, known by their first bytes. Bytes are counted while they are read; no length the server announces is believed.
/// No cookie, no referrer, no encoding asked for, one plain User-Agent, no trace headers.
/// </summary>
public sealed class OutsidePictures : IOutsidePictures, IDisposable
{
    public const int MaxPictures = 60, MaxRedirects = 3, PerCall = 6, InAll = 24;
    public const int PictureBytes = 5 * 1024 * 1024;
    public const long TotalBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan PictureTime = TimeSpan.FromSeconds(5);
    public const string UserAgent = "Mozilla/5.0";

    private const int MaxAddress = 4000;
    private static readonly HashSet<string> Registries = new(StringComparer.OrdinalIgnoreCase) { "co", "com", "net", "org", "ac", "gov", "edu", "or", "ne", "gv" };

    private readonly Func<string?> _ownHost;
    private readonly Func<OutboundRules, HttpMessageHandler> _handler;
    private readonly TimeSpan _time;
    private readonly SemaphoreSlim _all = new(InAll, InAll);

    public OutsidePictures(PasskeySite site) : this(() => site.Where?.RpId, Handler, PictureTime) { }

    /// <summary>Only for tests: the own host, the handler and the time of one picture.</summary>
    internal OutsidePictures(Func<string?> ownHost, Func<OutboundRules, HttpMessageHandler>? handler = null, TimeSpan? time = null) =>
        (_ownHost, _handler, _time) = (ownHost, handler ?? Handler, time ?? PictureTime);

    /// <summary>The guarded handler the fetcher uses: Outbound's, without a drain of refused answers, with short answer heads and without the headers of the request's trace.</summary>
    internal static SocketsHttpHandler Handler(OutboundRules rules)
    {
        var handler = Outbound.CreateHandler(rules);
        handler.ActivityHeadersPropagator = null;
        handler.MaxResponseHeadersLength = 32;       // kB
        handler.MaxResponseDrainSize = 0;
        return handler;
    }

    public void Dispose() => _all.Dispose();

    public async Task<IReadOnlyDictionary<string, OutsidePicture?>> FetchAsync(IReadOnlyList<string> addresses, long totalBytes, CancellationToken ct)
    {
        var result = new Dictionary<string, OutsidePicture?>(StringComparer.Ordinal);
        var wanted = addresses.Distinct(StringComparer.Ordinal).Take(MaxPictures).ToList();
        if (wanted.Count == 0 || ct.IsCancellationRequested) return result;
        try
        {
            var own = _ownHost()?.Trim().TrimEnd('.').ToLowerInvariant();
            var refused = new List<IPNetwork>();
            if (own is { Length: > 0 })
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(_time);
                if (await OwnNetworksAsync(own, limit.Token) is not { } found) return result;       // known but not to be looked up: fetch nothing
                refused = found;
            }
            var rules = new OutboundRules(Ports: new HashSet<int> { 443 }, BlockOwn: true, Refused: refused);
            using var client = new HttpClient(_handler(rules), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            var budget = new Budget(totalBytes);
            using var mine = new SemaphoreSlim(PerCall, PerCall);
            var work = wanted.Select(async address =>
            {
                try
                {
                    await mine.WaitAsync(ct);
                    try
                    {
                        await _all.WaitAsync(ct);
                        try
                        {
                            var picture = await OneAsync(client, address, rules, own, budget, ct);
                            if (picture is not null || !ct.IsCancellationRequested) lock (result) result[address] = picture;
                        }
                        finally { _all.Release(); }
                    }
                    finally { mine.Release(); }
                }
                catch (OperationCanceledException) { }
            }).ToList();
            await Task.WhenAll(work);
        }
        catch (OperationCanceledException) { }
        return result;
    }

    /// <summary>The addresses the app's own public name leads to (an IPv6 one with its /64, the network of a home connection), or null when it cannot be looked up.</summary>
    private static async Task<List<IPNetwork>?> OwnNetworksAsync(string own, CancellationToken ct)
    {
        try
        {
            var found = Outbound.TestResolve.Value is { } resolve ? resolve(own) : await Dns.GetHostAddressesAsync(own, ct).ConfigureAwait(false);
            var list = new List<IPNetwork>();
            foreach (var address in found.Select(Outbound.Unwrap))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork) { list.Add(new IPNetwork(address, 32)); continue; }
                var bytes = address.GetAddressBytes();
                Array.Clear(bytes, 8, 8);
                list.Add(IPAddress.IsLoopback(address) ? new IPNetwork(address, 128) : new IPNetwork(new IPAddress(bytes), 64));
            }
            return list.Count == 0 ? null : list;
        }
        catch (Exception e) when (e is SocketException or ArgumentException or OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Whether the host is the app's own domain or lies under it: the public name itself, everything below it, and (when the name has a part before its domain, <c>mail.example.com</c>) the domain above and everything
    /// below that, so the sibling apps of the same domain are not asked either. <c>example.co.uk</c> is no part of <c>co.uk</c>.
    /// </summary>
    internal static bool IsOwnDomain(string host, string own)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        if (Under(host, own)) return true;
        var labels = own.Split('.');
        if (labels.Length < 3 || (labels[^1].Length == 2 && Registries.Contains(labels[^2]) && labels.Length < 4)) return false;
        return Under(host, string.Join('.', labels[1..]));

        static bool Under(string host, string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
    }

    /// <summary>The address as it is asked for: <c>http:</c> and <c>//</c> as https, else null unless it passes the rules and is not the app's own.</summary>
    private static Uri? Checked(string text, OutboundRules rules, string? own)
    {
        if (text.Length is 0 or > MaxAddress) return null;
        text = text.Trim();
        if (text.StartsWith("//", StringComparison.Ordinal)) text = "https:" + text;
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text["http://".Length..];
        var ok = Outbound.CheckAddress(text, rules);
        if (!ok.Ok || ok.Value!.Scheme != Uri.UriSchemeHttps) return null;
        return own is { Length: > 0 } && IsOwnDomain(ok.Value.IdnHost, own) ? null : ok.Value;
    }

    private async Task<OutsidePicture?> OneAsync(HttpClient client, string address, OutboundRules rules, string? own, Budget budget, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_time);        // for the picture with all its redirects
        try
        {
            var uri = Checked(address, rules, own);
            for (var hop = 0; uri is not null && hop <= MaxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
                using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (answer.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (answer.Headers.Location is not { } location) return null;
                    uri = Checked((location.IsAbsoluteUri ? location : new Uri(uri, location)).AbsoluteUri, rules, own);
                    continue;
                }
                return answer.StatusCode == HttpStatusCode.OK ? await ReadAsync(answer.Content, budget, limit.Token) : null;
            }
            return null;
        }
        catch (Exception) { return null; }       // whatever a stranger's server does, the picture is just missing; its address is nobody's to log
    }

    private static async Task<OutsidePicture?> ReadAsync(HttpContent content, Budget budget, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var data = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (await stream.ReadAsync(chunk, ct).ConfigureAwait(false) is > 0 and var read)
        {
            if (data.Length + read > PictureBytes || !budget.Take(read)) return null;
            data.Write(chunk, 0, read);
        }
        var bytes = data.ToArray();
        var type = FileKinds.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, FileKinds.HeadBytes)));
        return FileKinds.IsImage(type) ? new OutsidePicture(bytes, type) : null;
    }

    private sealed class Budget(long bytes)
    {
        private long _left = bytes;
        public bool Take(int n) => Interlocked.Add(ref _left, -n) >= 0;
    }
}
