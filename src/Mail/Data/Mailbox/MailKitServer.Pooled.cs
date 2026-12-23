using MailKit;

namespace Mail.Data.Mailbox;

// What a connection that is kept ready needs (IPooledServer), and the count of the questions asked over it.
public sealed partial class MailKitServer
{
    private QuestionCounter _counter = new(null);

    public bool Usable => _imap.IsConnected && _imap.IsAuthenticated;
    public int Questions => _counter.Count;
    public Task NoopAsync(CancellationToken ct) => Guard(async () => await _imap.NoOpAsync(ct));
    public Task PrepareAsync(CancellationToken ct) => Guard(async () => { await AllFoldersAsync(ct); });
    public void ForgetFolders() => (_folders, _roles) = (null, null);
    public void ForgetPassword() => _password = null;

    /// <summary>Counts the commands a connection sends (their tags at the start of a line), and hands everything on to the logger a test set. Nothing of what is sent is kept.</summary>
    private sealed class QuestionCounter(IProtocolLogger? inner) : IProtocolLogger
    {
        private int _count;
        private bool _lineStart = true;

        public int Count => Volatile.Read(ref _count);

        public IAuthenticationSecretDetector? AuthenticationSecretDetector
        {
            get => inner?.AuthenticationSecretDetector;
            set { if (inner is not null) inner.AuthenticationSecretDetector = value; }
        }

        public void LogConnect(Uri uri) => inner?.LogConnect(uri);

        public void LogClient(byte[] buffer, int offset, int count)
        {
            for (var i = offset; i < offset + count; i++)
            {
                if (_lineStart && IsTag(buffer.AsSpan(i, offset + count - i))) Interlocked.Increment(ref _count);
                _lineStart = buffer[i] == '\n';
            }
            inner?.LogClient(buffer, offset, count);
        }

        public void LogServer(byte[] buffer, int offset, int count) => inner?.LogServer(buffer, offset, count);

        // MailKit's tags: a capital letter and eight digits, then a space
        private static bool IsTag(ReadOnlySpan<byte> line)
        {
            if (line.Length < 10 || line[0] is < (byte)'A' or > (byte)'Z' || line[9] != ' ') return false;
            for (var i = 1; i < 9; i++) if (line[i] is < (byte)'0' or > (byte)'9') return false;
            return true;
        }

        public void Dispose() => inner?.Dispose();
    }
}
