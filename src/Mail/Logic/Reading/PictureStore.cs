using Base.Web.Net;
using Mail.Data.Mailbox;

namespace Mail.Reading;

/// <summary>
/// Pictures from outside that were fetched a moment ago, so that going back to a mail asks the sender's server for nothing again (DECISIONS 61): in memory only, never on disk or in the database, under person + account +
/// address, for at most 15 minutes, with a limit per person and in all. An address that gave no picture is kept as such (null), so it is not asked again either.
/// </summary>
public sealed class PictureStore : IDisposable
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(14.5);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    public const long PersonLimit = 16 * 1024 * 1024, TotalLimit = 32 * 1024 * 1024;

    private readonly record struct Key(Guid Owner, Guid Account, string Address);

    private readonly record struct Entry(OutsidePicture? Picture, DateTimeOffset Until, long Order, long Size);

    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _sweep;
    private readonly long _person, _total;
    private readonly AccountStore? _store;
    private long _order;

    public PictureStore(TimeProvider clock, AccountStore? store = null, long personLimit = PersonLimit, long totalLimit = TotalLimit)
    {
        (_clock, _store, _person, _total) = (clock, store, personLimit, totalLimit);
        if (store is not null) store.Changed += Forget;          // a mailbox changed or removed: nothing of it stays
        _sweep = clock.CreateTimer(_ => { lock (_gate) Sweep(); }, null, SweepEvery, SweepEvery);
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    public void Put(Guid owner, Guid account, string address, OutsidePicture? picture)
    {
        var size = address.Length * 2L + 100 + (picture?.Data.Length ?? 0);
        if (size > _person || size > _total) return;
        lock (_gate)
        {
            Sweep();
            var key = new Key(owner, account, address);
            _entries.Remove(key);
            MakeRoom(k => k.Owner == owner, _person - size);
            MakeRoom(_ => true, _total - size);
            _entries[key] = new Entry(picture, _clock.GetUtcNow() + Keep, ++_order, size);
        }
    }

    /// <summary>Whether this person's account asked for the address a moment ago, and what it gave.</summary>
    public bool TryGet(Guid owner, Guid account, string address, out OutsidePicture? picture)
    {
        lock (_gate)
        {
            var found = _entries.TryGetValue(new Key(owner, account, address), out var e) && _clock.GetUtcNow() < e.Until;
            picture = found ? e.Picture : null;
            return found;
        }
    }

    /// <summary>Drops everything of a mailbox.</summary>
    public void Forget(Guid account)
    {
        lock (_gate)
            foreach (var key in _entries.Keys.Where(k => k.Account == account).ToList()) _entries.Remove(key);
    }

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var key in _entries.Where(e => now >= e.Value.Until).Select(e => e.Key).ToList()) _entries.Remove(key);
    }

    private void MakeRoom(Func<Key, bool> whose, long limit)
    {
        var held = _entries.Where(e => whose(e.Key)).OrderBy(e => e.Value.Order).ToList();
        var used = held.Sum(e => e.Value.Size);
        foreach (var e in held)
        {
            if (used <= limit) return;
            _entries.Remove(e.Key);
            used -= e.Value.Size;
        }
    }

    public void Dispose()
    {
        if (_store is not null) _store.Changed -= Forget;
        _sweep.Dispose();
    }
}

/// <summary>At most <see cref="AtOnce"/> mails with pictures are made at the same time in the whole app: the heap has a hard ceiling (Dockerfile) and each takes tens of megabytes. One for the app.</summary>
public sealed class PictureBuilds : IDisposable
{
    public const int AtOnce = 2;

    private readonly SemaphoreSlim _slots = new(AtOnce, AtOnce);

    /// <summary>A place, held until it is disposed; null when none came free before <paramref name="deadline"/>.</summary>
    public async Task<IDisposable?> EnterAsync(CancellationToken deadline)
    {
        try { await _slots.WaitAsync(deadline); }
        catch (OperationCanceledException) { return null; }
        return new Place(_slots);
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Place(SemaphoreSlim slots) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0) slots.Release();
        }
    }
}

/// <summary>The HTML with <paramref name="Mark"/> and a number wherever a picture belongs.</summary>
public sealed record MarkedMail(string Html, string Mark, IReadOnlyList<OutsidePicture> Pictures, IDisposable? Place);

/// <summary>The pictures of one mail: from the store, the rest from the fetcher until <see cref="Wait"/> is over, within the limits of one mail.</summary>
public static class MailPictures
{
    /// <summary>How long the frame with pictures waits for its turn and for them; what is missing then stays empty.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(4);

    /// <summary>The HTML with marks where its pictures belong (base's <c>LockedHtml.Answer</c> writes them into the answer), and the place it holds until it has been sent. Without pictures: the HTML as it is, no place.</summary>
    public static async Task<MarkedMail> IntoAsync(string html, Guid owner, Guid account, IOutsidePictures fetcher, PictureStore store, PictureBuilds builds, CancellationToken ct, TimeSpan? wait = null)
    {
        var addresses = MailShape.OutsideAddresses(html, ct).Take(OutsidePictures.MaxPictures).ToList();
        var none = new MarkedMail(html, "", [], null);
        if (addresses.Count == 0) return none;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(wait ?? Wait);
        var place = await builds.EnterAsync(deadline.Token);
        ct.ThrowIfCancellationRequested();
        if (place is null) return none;
        try
        {
            var have = new Dictionary<string, OutsidePicture?>(StringComparer.Ordinal);
            var missing = new List<string>();
            long used = 0;
            foreach (var address in addresses)
                if (!store.TryGet(owner, account, address, out var kept)) missing.Add(address);
                else if (kept is null || used + kept.Data.Length <= OutsidePictures.TotalBytes) { have[address] = kept; used += kept?.Data.Length ?? 0; }
            if (missing.Count > 0)
                foreach (var (address, picture) in await fetcher.FetchAsync(missing, OutsidePictures.TotalBytes - used, deadline.Token))
                {
                    have[address] = picture;
                    store.Put(owner, account, address, picture);
                }
            var mark = "data:,mail-" + Guid.NewGuid().ToString("N") + "-";          // a mail cannot know it
            var pictures = new List<OutsidePicture>();
            var marked = MailShape.WithOutsidePictures(html, have, ct, picture =>
            {
                pictures.Add(picture);
                return mark + (pictures.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
            });
            return new MarkedMail(marked, mark, pictures, place);
        }
        catch
        {
            place.Dispose();
            throw;
        }
    }
}
