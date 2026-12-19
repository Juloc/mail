using System.Collections.Concurrent;
using Base.Data;
using Base.Service;
using Npgsql;

namespace Mail.Coupons;

/// <summary>
/// Who has a mailbox with a coupon source, kept in memory for the menu like <see cref="Mail.Tidy.TidyMenu"/>: a place's check reads no database, so the answer is remembered here. The coupon worker fills it at the start and each round,
/// saving or removing a mailbox updates the person's entry. It only decides what the MENU shows; the page names its permission itself (SEC-03).
/// </summary>
public static class CouponMenu
{
    private static readonly ConcurrentDictionary<Guid, bool> Wanted = new();

    public static bool Shows(Caller caller) => Wanted.ContainsKey(caller.UserId);

    public static void Set(Guid owner, bool on)
    {
        if (on) Wanted[owner] = true; else Wanted.TryRemove(owner, out _);
    }

    public static async Task RefreshAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        var owners = await db.QueryAsync("select distinct owner_id from mail_account where coupon_folder <> '' or coupon_promos", static r => r.GetGuid(0), ct);
        foreach (var gone in Wanted.Keys.Except(owners).ToList()) Wanted.TryRemove(gone, out _);
        foreach (var o in owners) Wanted[o] = true;
    }
}
