namespace Mail.Coupons;

/// <summary>The states of a <c>mail_coupon</c> row.</summary>
public static class CouponState
{
    public const string Open = "open", Used = "used", Hidden = "hidden";
}

/// <summary>One open coupon of the page. <see cref="GmailId"/> and <see cref="Subject"/> are of the mail it came from: the link "Mail öffnen" opens it.</summary>
public sealed record CouponRow(Guid Id, Guid AccountId, string Shop, string Code, string Value, DateOnly? Expires, string Subject, string GmailId = "");

/// <summary>The newest points balance of one shop.</summary>
public sealed record PointsRow(Guid Id, string Shop, string Balance, DateTimeOffset Found);

/// <summary>What the coupon page shows: the open coupons (soonest expiry first, no date last) and the newest points balance per shop.</summary>
public sealed record CouponView(IReadOnlyList<CouponRow> Open, IReadOnlyList<PointsRow> Points);

/// <summary>Where "Mail öffnen" leads: the mail's own page; for a mail without a lasting id the inbox list with the subject as its search, in the coupon's mailbox.</summary>
public static class CouponLink
{
    public static string Mail(CouponRow r) => Reading.MailLink.CanOpen(r.GmailId)
        ? Reading.MailLink.To(r.AccountId, r.GmailId, "/coupons")
        : "/?q=" + Uri.EscapeDataString(r.Subject) + "&account=" + r.AccountId.ToString("D");
}
