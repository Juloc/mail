using Base.Core;
using Base.Service;

namespace Mail.Coupons;

/// <summary>The coupon page's data in one call: the person's open coupons (soonest expiry first, no date last) and, per shop, the newest points balance. Only the caller's rows (DATA-01, DATA-03).</summary>
[Tool]
public sealed class ReadCoupons : Service<None, CouponView>
{
    public const int MaxOpen = 200, MaxPoints = 50;

    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    protected override async ValueTask<Result<CouponView>> Run(Call<None> c)
    {
        var open = await c.Sql.QueryAsync($"""
            select id, account_id, shop, code, value, expires, subject, gmail_id from mail_coupon
            where owner_id = $1 and state = 'open' and kind = 'coupon'
            order by expires nulls last, found desc, id limit {MaxOpen}
            """, static r => new CouponRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : DateOnly.FromDateTime(r.GetFieldValue<DateTime>(5)), r.GetString(6), r.GetString(7)), c.Ct, c.UserId);
        var points = await c.Sql.QueryAsync($"""
            select id, shop, balance, found from (
              select distinct on (lower(shop)) id, shop, balance, found from mail_coupon
              where owner_id = $1 and kind = 'points' and state <> 'hidden' order by lower(shop), found desc, id
            ) p order by lower(shop) limit {MaxPoints}
            """, static r => new PointsRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3)), c.Ct, c.UserId);
        return new CouponView(open, points);
    }
}

/// <summary>"Erledigt": the coupon is used, so it leaves the list. Only the caller's own open coupon counts; another person's id is "not found" (DATA-03). A tool: it only hides a row, and <c>reopen_coupon</c> takes it back.</summary>
[Tool]
public sealed class FinishCoupon : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.read") { Undo = typeof(ReopenCoupon), GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var changed = await c.Tx.ExecAsync("update mail_coupon set state = 'used' where owner_id = $1 and id = $2 and state = 'open'", c.Ct, c.UserId, c.In);
        if (changed == 0) return Error.NotFound("coupons.not_found", "This coupon is not there (anymore).");
        return new None();
    }
}

/// <summary>The Undo of "Erledigt": a coupon marked used is open again. Only the caller's own used coupon counts; any other id (open already, another person's, gone) is "not found", so it never changes what <c>finish_coupon</c> left alone (DATA-03).</summary>
[Tool]
public sealed class ReopenCoupon : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.read") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var changed = await c.Tx.ExecAsync("update mail_coupon set state = 'open' where owner_id = $1 and id = $2 and state = 'used'", c.Ct, c.UserId, c.In);
        if (changed == 0) return Error.NotFound("coupons.not_found", "This coupon is not there (anymore).");
        return new None();
    }
}
