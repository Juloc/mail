using System.Text;
using System.Text.Json;
using Base.Accounts;
using Base.Data;
using Base.Ui;
using Base.Web;
using Base.Web.Notifications;
using Base.Web.Settings;
using Mail.Sync;
using Npgsql;

namespace Mail.Coupons;

/// <summary>
/// The daily step of the coupon list (DECISIONS 27), run on every tick of the worker (it is cheap and changes something only once a day per person): per person, in THEIR zone, today is the date of their day.
/// "Drop expired": a coupon whose <c>expires</c> lies before today goes. The reminder: an open coupon that expires within <see cref="RemindDays"/> days (today included) and has not been told about yet gets ONE notification through the base's
/// <see cref="Notifier"/> (SHELL-05), in the person's language, linking to the page; <c>notified_at</c> is set first, so it is told once even if two rounds meet. A coupon without a date is never told about.
/// Logs counts only.
/// </summary>
public sealed class CouponExpiry(NpgsqlDataSource db, Notifier notifier, PersonZone zoneOf, SettingsStore settings, TextCatalog texts, TimeProvider clock, ILogger<CouponExpiry> log)
{
    public const int RemindDays = 3;
    public const string Kind = "coupon.expiring";

    public async Task<(int Dropped, int Reminded)> RunAsync(CancellationToken ct)
    {
        int dropped = 0, reminded = 0;
        foreach (var owner in await db.QueryAsync("select distinct owner_id from mail_coupon where expires is not null order by owner_id", static r => r.GetGuid(0), ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var zone = await zoneOf(owner, ct);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
                dropped += await db.ExecAsync("delete from mail_coupon where owner_id = $1 and expires < $2", ct, owner, today);
                reminded += await RemindAsync(owner, today, ct);
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The coupon expiry of a person failed: {Cause}.", SyncFailure.Cause(e)); }
        }
        if (dropped + reminded > 0) log.LogInformation("Coupon expiry: {Dropped} expired coupons dropped, {Reminded} reminders sent.", dropped, reminded);
        return (dropped, reminded);
    }

    private async Task<int> RemindAsync(Guid owner, DateOnly today, CancellationToken ct)
    {
        var due = await db.QueryAsync("""
            select id, shop, expires from mail_coupon
            where owner_id = $1 and state = 'open' and kind = 'coupon' and notified_at is null and expires is not null and expires >= $2 and expires <= $3
            order by expires, id
            """, static r => (Id: r.GetGuid(0), Shop: r.GetString(1), Expires: DateOnly.FromDateTime(r.GetFieldValue<DateTime>(2))), ct, owner, today, today.AddDays(RemindDays));
        if (due.Count == 0) return 0;
        var set = texts.For(await LanguageAsync(owner, ct));
        var sent = 0;
        foreach (var c in due)
        {
            // claimed first: a second round that meets this one finds notified_at set and sends nothing
            if (await db.ExecAsync("update mail_coupon set notified_at = $3 where owner_id = $1 and id = $2 and notified_at is null", ct, owner, c.Id, clock.GetUtcNow()) == 0) continue;
            try
            {
                var date = DateOnlyText(set, c.Expires);
                await notifier.SendAsync(owner, new NotificationDraft(Kind, Fill(set, "coupons.remind_title", ("shop", c.Shop)), Fill(set, "coupons.remind_body", ("date", date)), "/coupons", "warn", "coupon-" + c.Id.ToString("N")), ct);
                sent++;
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct))
            {
                await db.ExecAsync("update mail_coupon set notified_at = null where owner_id = $1 and id = $2", CancellationToken.None, owner, c.Id);      // not told: tried again next tick
                log.LogWarning("A coupon reminder could not be sent: {Cause}.", SyncFailure.Cause(e));
            }
        }
        return sent;
    }

    /// <summary>The person's language setting (<c>lang</c>), else German; "system" and anything unknown read as the default.</summary>
    private async Task<string?> LanguageAsync(Guid owner, CancellationToken ct)
    {
        var all = await settings.GetAllAsync(owner, ct);
        if (!all.TryGetValue("lang", out var json)) return null;
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null; }
        catch (JsonException) { return null; }
    }

    private static string Fill(TextSet set, string key, params (string Name, string Value)[] words)
    {
        var text = System.Net.WebUtility.HtmlDecode(Encoding.UTF8.GetString(set.Get(key)));
        foreach (var (name, value) in words) text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return text;
    }

    private static string DateOnlyText(TextSet set, DateOnly day)
    {
        Span<char> b = stackalloc char[Format.BufferSize];
        return new string(b[..Format.Date(b, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), TimeZoneInfo.Utc, set.Format)]);
    }
}
