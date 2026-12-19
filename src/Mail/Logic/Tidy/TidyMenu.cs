using System.Collections.Concurrent;
using Base.Data;
using Base.Service;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// Who has a mailbox with the cleanup level review or auto, kept in memory for the menu: a place's check reads no database (it is asked for each page), so the answer is remembered here. The tidy worker fills it at the start and each round,
/// saving or removing a mailbox updates the person's entry. It only decides what the MENU shows; the page names its permission itself (SEC-03).
/// </summary>
public static class TidyMenu
{
    private static readonly ConcurrentDictionary<Guid, bool> Wanted = new();

    /// <summary>The place's check: shown to a person who has a mailbox that is not off.</summary>
    public static bool Shows(Caller caller) => Wanted.ContainsKey(caller.UserId);

    public static void Set(Guid owner, bool on)
    {
        if (on) Wanted[owner] = true; else Wanted.TryRemove(owner, out _);
    }

    /// <summary>Reads who has such a mailbox and replaces the memory with it.</summary>
    public static async Task RefreshAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        var owners = await db.QueryAsync("select distinct owner_id from mail_account where cleanup <> 'off'", static r => r.GetGuid(0), ct);
        foreach (var gone in Wanted.Keys.Except(owners).ToList()) Wanted.TryRemove(gone, out _);
        foreach (var o in owners) Wanted[o] = true;
    }
}
