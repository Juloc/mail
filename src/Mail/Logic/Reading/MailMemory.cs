using Mail.Data.Mailbox;

namespace Mail.Reading;

/// <summary>
/// The texts of mails opened a moment ago and of the newest inbox mails, so opening again is immediate: here in memory only, never in a log (on the server they lie sealed, <see cref="MailTexts"/>), under person + account + mail id, for at most
/// <see cref="Keep"/>, at most <see cref="Limit"/> bytes in all (the oldest give way), dropped when the mailbox is removed or changed. With them the ids of a conversation, for the same time. The state of a mail (read,
/// starred, folder) is taken from Mail's copy, not from here.
/// </summary>
public sealed class MailMemory : IDisposable
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(30);
    public const long Limit = 24 * 1024 * 1024;
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly record struct Key(Guid Owner, Guid Account, bool Thread, string Id);
    private sealed record Entry(object Value, long Size, DateTimeOffset Until, long Order);

    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly AccountStore? _store;
    private readonly ITimer _sweep;
    private readonly long _limit;
    private long _order, _held;

    public MailMemory(TimeProvider clock, AccountStore? store = null, long limit = Limit)
    {
        (_clock, _store, _limit) = (clock, store, limit);
        if (store is not null) store.Changed += Forget;
        _sweep = clock.CreateTimer(_ => { lock (_gate) Sweep(); }, null, SweepEvery, SweepEvery);
    }

    /// <summary>How many mails and conversations are held right now.</summary>
    public int Count { get { lock (_gate) return _entries.Count; } }

    public void Put(Guid owner, Guid account, ThreadMail mail)
    {
        if (mail.Header.GmailId.Length == 0) return;
        var size = 1024 + 2L * ((mail.Text?.Length ?? 0) + (mail.Html?.Length ?? 0)) + mail.Pictures.Sum(p => (long)p.Data.Length) + 256L * mail.Files.Count;
        Put(new Key(owner, account, false, mail.Header.GmailId), mail, size);
    }

    public ThreadMail? Get(Guid owner, Guid account, string mailId) => Get(new Key(owner, account, false, mailId)) as ThreadMail;

    public void PutThread(Guid owner, Guid account, string threadId, IReadOnlyList<ThreadMember> members) => Put(new Key(owner, account, true, threadId), members, 256 + 128L * members.Count);

    public IReadOnlyList<ThreadMember>? Thread(Guid owner, Guid account, string threadId) => Get(new Key(owner, account, true, threadId)) as IReadOnlyList<ThreadMember>;

    /// <summary>A mail just marked read or unread is remembered so (for the mails Mail's copy does not hold).</summary>
    public void MarkSeen(Guid owner, Guid account, IEnumerable<string> ids, bool seen)
    {
        lock (_gate)
            foreach (var id in ids)
            {
                var key = new Key(owner, account, false, id);
                if (_entries.TryGetValue(key, out var e) && e.Value is ThreadMail m) _entries[key] = e with { Value = m with { Header = m.Header with { Seen = seen } } };
            }
    }

    /// <summary>Drops everything of a mailbox.</summary>
    public void Forget(Guid account)
    {
        lock (_gate)
            foreach (var key in _entries.Keys.Where(k => k.Account == account).ToList()) Remove(key);
    }

    private object? Get(Key key)
    {
        lock (_gate) return _entries.TryGetValue(key, out var e) && _clock.GetUtcNow() < e.Until ? e.Value : null;
    }

    private void Put(Key key, object value, long size)
    {
        if (size > _limit) return;
        lock (_gate)
        {
            Sweep();
            Remove(key);
            if (_held + size > _limit)
                foreach (var old in _entries.OrderBy(e => e.Value.Order).Select(e => e.Key).ToList())
                {
                    Remove(old);
                    if (_held + size <= _limit) break;
                }
            _entries[key] = new Entry(value, size, _clock.GetUtcNow() + Keep, ++_order);
            _held += size;
        }
    }

    // under _gate
    private void Remove(Key key)
    {
        if (_entries.Remove(key, out var e)) _held -= e.Size;
    }

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var key in _entries.Where(e => now >= e.Value.Until).Select(e => e.Key).ToList()) Remove(key);
    }

    public void Dispose()
    {
        if (_store is not null) _store.Changed -= Forget;
        _sweep.Dispose();
    }
}
