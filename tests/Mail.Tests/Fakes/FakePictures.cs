using Base.Web.Net;

namespace Mail.Tests.Fakes;

/// <summary>The fetcher of pictures from outside, without any network: it notes what it was asked for and answers a made-up picture.</summary>
public sealed class FakePictures : IOutsidePictures
{
    public static readonly OutsidePicture Picture = new([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], "image/png");
    public const string Data = "data:image/png;base64,iVBORw0KGgo=";

    public List<string> Asked { get; } = [];

    /// <summary>Addresses that give no picture.</summary>
    public HashSet<string> Refused { get; } = [];

    /// <summary>The fetcher fails altogether.</summary>
    public bool Fails { get; set; }

    /// <summary>How long an answer takes, at most (a random part of it); like the real fetcher it gives up with nothing when it is cancelled.</summary>
    public TimeSpan Slow { get; set; }

    public async Task<IReadOnlyDictionary<string, OutsidePicture?>> FetchAsync(IReadOnlyList<string> addresses, long totalBytes, CancellationToken ct)
    {
        if (Fails) throw new OutOfMemoryException("made up");
        lock (Asked) Asked.AddRange(addresses);
        if (Slow > TimeSpan.Zero)
            try { await Task.Delay(Slow * Random.Shared.NextDouble(), ct); }
            catch (OperationCanceledException) { return new Dictionary<string, OutsidePicture?>(); }
        return addresses.ToDictionary(a => a, a => Refused.Contains(a) ? null : Picture);
    }
}
