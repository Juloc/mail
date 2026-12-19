namespace Mail.Coupons;

/// <summary>The states of a <c>mail_coupon</c> row.</summary>
public static class CouponState
{
    public const string Open = "open", Used = "used", Hidden = "hidden";
}

/// <summary>One open coupon of the page. <see cref="Subject"/> is the subject of the mail it came from: the link "Mail öffnen" looks it up by it.</summary>
public sealed record CouponRow(Guid Id, Guid AccountId, string Shop, string Code, string Value, DateOnly? Expires, string Subject);

/// <summary>The newest points balance of one shop.</summary>
public sealed record PointsRow(Guid Id, string Shop, string Balance, DateTimeOffset Found);

/// <summary>What the coupon page shows: the open coupons (soonest expiry first, no date last) and the newest points balance per shop.</summary>
public sealed record CouponView(IReadOnlyList<CouponRow> Open, IReadOnlyList<PointsRow> Points);

/// <summary>Where "Mail öffnen" leads. One place, so the day the mail has a read page of its own only this changes: for now the inbox list with the subject as its search, in the coupon's mailbox.</summary>
public static class CouponLink
{
    public static string Mail(CouponRow r) => "/?q=" + Uri.EscapeDataString(r.Subject) + "&account=" + r.AccountId.ToString("D");
}
