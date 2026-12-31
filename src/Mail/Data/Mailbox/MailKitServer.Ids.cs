using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Search;

namespace Mail.Data.Mailbox;

// The lasting id of a mail and of a conversation on a server that gives none itself. Gmail has both (X-GM-MSGID, X-GM-THRID) and some servers have OBJECTID (EMAILID, THREADID); most have neither.
public sealed partial class MailKitServer
{
    /// <summary>
    /// The id of a mail that stays when its UID or folder changes: Gmail's message id, else IMAP's EMAILID, else one made from what a move and a copy keep as it is — Message-ID, Date line, sender, subject and size.
    /// It begins with the day of the Date line, so the mail is found again by asking for that day alone. Two copies that are the same in all of these have one id (they are the same mail), and <see cref="IMailServer.FindAsync"/> names both.
    /// </summary>
    private string IdOf(IMessageSummary s) =>
        s.GMailMessageId is { } g ? g.ToString(CultureInfo.InvariantCulture)
        : s.EmailId is { Length: > 0 } e ? e
        : _gmail || _objectId || s.Envelope is not { } envelope || s.Size is not { } size ? ""
        : DerivedId(envelope.MessageId, envelope.Date, envelope.From.ToString(), envelope.Subject, size);

    /// <summary>The id made from the head of a mail; public for the tests.</summary>
    public static string DerivedId(string? messageId, DateTimeOffset? date, string? from, string? subject, long size)
    {
        var told = string.Join('\n', messageId, date?.ToString("O", CultureInfo.InvariantCulture), from, subject, size.ToString(CultureInfo.InvariantCulture));
        var day = date is { } d ? DateOnly.FromDateTime(d.DateTime).DayNumber : 0;
        return "x" + day.ToString(CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(told)))[..32];
    }

    /// <summary>The day of a made id; 0 for a mail without a Date line, null for anything that is no made id.</summary>
    private static int? DayOf(string id) =>
        id.Length > 2 && id[0] == 'x' && id.IndexOf('-') is > 1 and var dash && int.TryParse(id.AsSpan(1, dash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day <= DateOnly.MaxValue.DayNumber - 2 ? day : null;

    /// <summary>
    /// The id of the conversation a mail belongs to: Gmail's, else IMAP's THREADID, else made from the first mail it names (the first of References, else In-Reply-To, else the mail itself), which all answers of a
    /// conversation share. A mail that names nothing and has no Message-ID stands alone.
    /// </summary>
    private string ThreadOf(IMessageSummary s)
    {
        if (s.GMailThreadId is { } t) return t.ToString(CultureInfo.InvariantCulture);
        if (s.ThreadId is { Length: > 0 } id) return id;
        if (_gmail) return "";
        var root = ThreadIds.Clean(s.References?.FirstOrDefault()) ?? ThreadIds.Clean(s.Envelope?.InReplyTo?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()) ?? ThreadIds.Clean(s.Envelope?.MessageId);
        return root is null ? "" : "r-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..32];
    }

    /// <summary>A folder up to this size is read whole when the day of a made id finds nothing (a server that searches Date lines otherwise than they are written).</summary>
    private const int LookWhole = 2000;

    // one more copy of a mail: an id may stand more than once in a folder
    private static void Note(Dictionary<string, SortedSet<uint>> found, string id, uint uid)
    {
        if (!found.TryGetValue(id, out var uids)) found[id] = uids = [];
        uids.Add(uid);
    }

    /// <summary>The UIDs of the wanted made ids in the open folder, every copy of each: only the mails of their days are asked for.</summary>
    private async Task FindDerivedAsync(IMailFolder f, IReadOnlyCollection<string> wanted, Dictionary<string, SortedSet<uint>> found, CancellationToken ct)
    {
        var days = wanted.Select(DayOf).OfType<int>().Distinct().ToList();
        if (days.Count == 0 || f.Count == 0) return;
        var items = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Size);
        void Take(IEnumerable<IMessageSummary> summaries)
        {
            foreach (var s in summaries)
                if (IdOf(s) is var id && wanted.Contains(id)) Note(found, id, s.UniqueId.Id);
        }
        if (days.All(d => d > 0))
            foreach (var group in days.Chunk(20))
            {
                var query = group.Select(d => DateOnly.FromDayNumber(d))
                    .Select<DateOnly, SearchQuery>(d => SearchQuery.SentSince(d.AddDays(-1).ToDateTime(TimeOnly.MinValue)).And(SearchQuery.SentBefore(d.AddDays(2).ToDateTime(TimeOnly.MinValue))))
                    .Aggregate((a, b) => a.Or(b));
                var hits = await f.SearchAsync(query, ct);
                if (hits.Count > 0) Take(await f.FetchAsync(hits, items, ct));
            }
        if (wanted.Any(w => DayOf(w) is not null && !found.ContainsKey(w)) && (f.Count <= LookWhole || days.Contains(0))) Take(await f.FetchAsync(0, -1, items, ct));
    }
}
