using System.Collections.Concurrent;

namespace Mail.Organize;

/// <summary>
/// What the questions before a step said would go (C-33), per mail: how many copies of it lay in the folder then. A step that would take more than that does not run, it is asked again. In memory, for a day.
/// </summary>
public sealed class Questions(TimeProvider clock)
{
    private static readonly TimeSpan Kept = TimeSpan.FromDays(1);
    private readonly ConcurrentDictionary<(Guid Owner, Guid Account, string Folder, string Id), (int Copies, DateTimeOffset At)> _said = new();

    public void Say(Guid owner, Guid account, string folder, IReadOnlyDictionary<string, IReadOnlyList<uint>> found)
    {
        var now = clock.GetUtcNow();
        foreach (var old in _said.Where(x => now - x.Value.At > Kept).Select(x => x.Key).ToList()) _said.TryRemove(old, out _);
        foreach (var (id, uids) in found) _said[(owner, account, folder, id)] = (uids.Count, now);
    }

    /// <summary>Whether the folder holds more of one of these mails than a question said. What was said about them is used up.</summary>
    public bool MoreThanSaid(Guid owner, Guid account, string folder, IReadOnlyDictionary<string, IReadOnlyList<uint>> found)
    {
        var more = false;
        foreach (var (id, uids) in found)
            if (_said.TryRemove((owner, account, folder, id), out var said) && clock.GetUtcNow() - said.At <= Kept && uids.Count > said.Copies) more = true;
        return more;
    }
}
