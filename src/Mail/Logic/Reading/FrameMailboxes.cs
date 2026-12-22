using Mail.Data.Mailbox;

namespace Mail.Reading;

/// <summary>
/// The mailbox the frames of one person's account share when <see cref="HtmlStore"/> has their HTML no more: a page with ten framed mails asks for them all at once, and each would open a connection of its own (Gmail allows
/// few). They wait for each other, one connection is opened, the next in line uses it and the last one closes it. Nothing is held once nobody waits.
/// </summary>
public sealed class FrameMailboxes
{
    private sealed class Line
    {
        public readonly SemaphoreSlim Turn = new(1, 1);
        public IMailServer? Server;
        public int Users;          // in the line or at its head; changed under _gate only
    }

    private readonly Dictionary<(Guid Owner, Guid Account), Line> _lines = [];
    private readonly Lock _gate = new();

    /// <summary>Waits for this account's turn; dispose it to let the next one in.</summary>
    public async Task<Turn> WaitAsync(Guid owner, Guid account, CancellationToken ct)
    {
        var key = (owner, account);
        Line line;
        lock (_gate)
        {
            if (!_lines.TryGetValue(key, out line!)) _lines[key] = line = new Line();
            line.Users++;
        }
        try { await line.Turn.WaitAsync(ct); }
        catch
        {
            await LeaveAsync(key, line);
            throw;
        }
        return new Turn(this, key, line);
    }

    private async ValueTask LeaveAsync((Guid, Guid) key, Line line)
    {
        IMailServer? done = null;
        lock (_gate)
            if (--line.Users == 0)
            {
                _lines.Remove(key);
                done = line.Server;
            }
        if (done is not null) await done.DisposeAsync();
    }

    /// <summary>The head of the line: the connection the one before left open, or none yet.</summary>
    public sealed class Turn : IAsyncDisposable
    {
        private readonly FrameMailboxes _all;
        private readonly (Guid, Guid) _key;
        private readonly Line _line;

        internal Turn(FrameMailboxes all, (Guid, Guid) key, object line) => (_all, _key, _line) = (all, key, (Line)line);

        public IMailServer? Server { get => _line.Server; set => _line.Server = value; }

        /// <summary>The connection failed: it is not handed on.</summary>
        public async ValueTask DropAsync()
        {
            var broken = _line.Server;
            _line.Server = null;
            if (broken is not null) await broken.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _line.Turn.Release();
            await _all.LeaveAsync(_key, _line);
        }
    }
}
