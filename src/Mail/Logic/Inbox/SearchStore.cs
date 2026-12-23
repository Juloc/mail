namespace Mail.Inbox;

/// <summary>
/// The last search answer of a person, so the list beside an opened mail does not ask Gmail again at every click: in memory only, rows of a list and never the text of a mail, one answer per person, at most
/// <see cref="Persons"/> persons, for <see cref="Keep"/>, dropped when a mailbox of the person is removed. It answers only the session it was made in: after a sign-out that session is gone and nothing reads it
/// any more (base tells an app no plain sign-out; blocked, a new password and "sign out everywhere" drop it at once, <see cref="ForgetOnPersonChange"/>). A miss is no error: the search is asked again.
/// </summary>
public sealed class SearchStore : IDisposable
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    public const int Persons = 200;

    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly record struct Entry(Guid Session, string Key, SearchAnswer Answer, DateTimeOffset Until, long Order);

    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _sweep;
    private long _order;

    public SearchStore(TimeProvider clock)
    {
        _clock = clock;
        _sweep = clock.CreateTimer(_ => { lock (_gate) Sweep(); }, null, SweepEvery, SweepEvery);
    }

    /// <summary>How many persons have an answer here right now.</summary>
    public int Count { get { lock (_gate) return _entries.Count; } }

    public void Put(Guid owner, Guid session, string key, SearchAnswer answer)
    {
        lock (_gate)
        {
            Sweep();
            _entries.Remove(owner);
            if (_entries.Count >= Persons) _entries.Remove(_entries.MinBy(e => e.Value.Order).Key);
            _entries[owner] = new Entry(session, key, answer, _clock.GetUtcNow() + Keep, ++_order);
        }
    }

    public SearchAnswer? Get(Guid owner, Guid session, string key)
    {
        lock (_gate)
            return _entries.TryGetValue(owner, out var e) && e.Session == session && e.Key == key && _clock.GetUtcNow() < e.Until ? e.Answer : null;
    }

    /// <summary>Mails the person has just read are shown as read in the answer that is kept.</summary>
    public void MarkSeen(Guid owner, Guid account, IReadOnlyCollection<string> mailIds)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(owner, out var e)) return;
            // only the heads held here: a mail of Mail's copy is read from the copy again
            foreach (var hit in e.Answer.Hits)
                if (hit.Account == account && hit.Row is { } row && mailIds.Contains(hit.GmailId)) hit.Row = row with { Seen = true };
        }
    }

    public void Forget(Guid owner)
    {
        lock (_gate) _entries.Remove(owner);
    }

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var key in _entries.Where(e => now >= e.Value.Until).Select(e => e.Key).ToList()) _entries.Remove(key);
    }

    public void Dispose() => _sweep.Dispose();
}

/// <summary>Drops the person's kept search answer when their sessions end by a change of the person.</summary>
public sealed class ForgetOnPersonChange(SearchStore searches) : Base.Accounts.IPersonChanged
{
    public Task ChangedAsync(Base.Accounts.PersonChange change, CancellationToken ct)
    {
        searches.Forget(change.PersonId);
        return Task.CompletedTask;
    }
}
