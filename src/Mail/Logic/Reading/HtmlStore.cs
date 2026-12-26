namespace Mail.Reading;

/// <summary>
/// The HTML of mails a person has just opened, kept for the request the locked frame will make of its own (DECISIONS 39): in memory only, never on disk or in a log, under person + account + mail id, for at most five minutes,
/// with a limit per person and in all, and dropped when the mailbox is removed. A miss is no error: the mail is read from the mailbox again.
/// </summary>
public sealed class HtmlStore : IDisposable
{
    /// <summary>An entry is readable for this long; the sweep then removes it from memory, so it is gone after five minutes.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(4.5);

    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    public const long PersonLimit = 8 * 1024 * 1024, TotalLimit = 16 * 1024 * 1024;          // with MailMemory and PictureStore well under half the heap limit of the Dockerfile

    private readonly record struct Key(Guid Owner, Guid Account, string Id);

    private readonly record struct Entry(MarkedMail Mail, DateTimeOffset Until, long Order)
    {
        // two bytes per character, and the mail's own pictures as they are
        public long Size => Mail.Html.Length * 2L + Mail.Pictures.Sum(p => (long)p.Data.Length);
    }

    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _sweep;
    private readonly long _person, _total;
    private long _order;

    public HtmlStore(TimeProvider clock, long personLimit = PersonLimit, long totalLimit = TotalLimit)
    {
        (_clock, _person, _total) = (clock, personLimit, totalLimit);
        _sweep = clock.CreateTimer(_ => { lock (_gate) Sweep(); }, null, SweepEvery, SweepEvery);
    }

    /// <summary>How many mails are held right now.</summary>
    public int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary>Keeps a mail's HTML; the oldest of the person, then of all, give way. A mail larger than the person's limit is not kept.</summary>
    public void Put(Guid owner, Guid account, string mailId, string html) => Put(owner, account, mailId, new MarkedMail(html, "", []));

    /// <summary>The same with the marks and the mail's own pictures.</summary>
    public void Put(Guid owner, Guid account, string mailId, MarkedMail mail)
    {
        var entry = new Entry(mail, _clock.GetUtcNow() + Keep, 0);
        if (entry.Size > _person || entry.Size > _total) return;
        lock (_gate)
        {
            Sweep();
            var key = new Key(owner, account, mailId);
            _entries.Remove(key);
            MakeRoom(k => k.Owner == owner, _person - entry.Size);
            MakeRoom(_ => true, _total - entry.Size);
            _entries[key] = entry with { Order = ++_order };
        }
    }

    /// <summary>The HTML of this person's mail, or null: never kept, too old, or another person's or account's.</summary>
    public MarkedMail? Get(Guid owner, Guid account, string mailId)
    {
        lock (_gate)
            return _entries.TryGetValue(new Key(owner, account, mailId), out var e) && _clock.GetUtcNow() < e.Until ? e.Mail : null;
    }

    /// <summary>Drops everything of one mailbox of a person.</summary>
    public void Forget(Guid owner, Guid account)
    {
        lock (_gate)
            foreach (var key in _entries.Keys.Where(k => k.Owner == owner && k.Account == account).ToList()) _entries.Remove(key);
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

    public void Dispose() => _sweep.Dispose();
}
