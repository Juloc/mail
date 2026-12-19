using Base.Core;
using Base.Service;
using Base.Ui;

namespace Mail.Coupons;

/// <summary>
/// "Gutscheine" (S3): the coupons the AI found in offer mails, soonest expiry first (no date last): shop, code as plain selectable text, value, how long it is valid, a link "Mail öffnen" and "Erledigt". Below, "Punktestände": the newest points
/// balance per shop. "Erledigt" is a plain form with the token and the origin (SEC-04), so the page works without script. One service call to show it (PERF-01), one to act. Everything the AI wrote is written as text (SEC-05).
/// </summary>
[Page("/coupons", "mail.read", MaxBody = 4096)]
public sealed class CouponsPage(ReadCoupons read, FinishCoupon finish) : Page
{
    private CouponView _view = new([], []);

    private static DateOnly Today(ref Html h) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.Context.Now, h.Context.Zone).DateTime);

    private static readonly Column<CouponRow>[] OpenColumns =
    [
        new("coupons.col.shop", static (ref Html h, CouponRow r) => h.Text(r.Shop)),
        // the code is plain text the person can select and copy (a copy button waits until the base has one)
        new("coupons.col.code", static (ref Html h, CouponRow r) =>
        {
            if (r.Code.Length == 0) { h.Open(Tag.Span); h.Class("muted"u8); h.T("coupons.no_code"); h.Close(Tag.Span); return; }
            h.Open(Tag.Span); h.Class("coupon-code"u8); h.Text(r.Code); h.Close(Tag.Span);
        }),
        new("coupons.col.value", static (ref Html h, CouponRow r) => h.Text(r.Value)) { From = ColumnFrom.M },
        new("coupons.col.expires", static (ref Html h, CouponRow r) =>
        {
            if (r.Expires is not { } day) { h.T("coupons.exp_none"); return; }
            var days = day.DayNumber - Today(ref h).DayNumber;
            if (days < 0) h.T("coupons.exp_over"); else if (days == 0) h.T("coupons.exp_today"); else h.Plural("coupons.exp_in", days);
        }) { Width = ColumnWidth.Medium },
        new("coupons.col.mail", static (ref Html h, CouponRow r) => new LinkButton(CouponLink.Mail(r), "coupons.open_mail", ButtonKind.Quiet) { IconName = Ic.External }.Write(ref h)) { From = ColumnFrom.M },
        // one small form per row: "Erledigt" posts the row's id as the value of the button
        new("coupons.col.done", static (ref Html h, CouponRow r) =>
            new Form("/coupons", new Button("coupons.done", ButtonKind.Quiet) { IconName = Ic.Check, Name = "done", Value = r.Id.ToString("D") }) { Layout = "" }.Write(ref h)) { End = true },
    ];

    private static readonly Column<PointsRow>[] PointsColumns =
    [
        new("coupons.col.shop", static (ref Html h, PointsRow r) => h.Text(r.Shop)),
        new("coupons.col.balance", static (ref Html h, PointsRow r) => h.Text(r.Balance)),
        new("coupons.col.seen", static (ref Html h, PointsRow r) => h.Stamp(r.Found)) { From = ColumnFrom.M, Width = ColumnWidth.Medium },
    ];

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(read, default);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _view = result.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!Guid.TryParse(form.Get("done"), out var id)) return PageResult.Redirect("/coupons");
        var done = await c.Run(finish, id);
        return done.Ok ? PageResult.Redirect("/coupons", "coupons.did_done") : PageResult.Again(done.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("coupons.title");
        if (_view.Open.Count == 0 && _view.Points.Count == 0)
        {
            page.Add(new Card(null, new EmptyState(Ic.Coin, "coupons.empty", "coupons.empty_text")));
            return;
        }
        if (_view.Open.Count > 0)
            page.Add(new Card("coupons.open", new Muted("coupons.open_text"), new Table<CouponRow>(_view.Open, OpenColumns, "coupons.empty") { LabelKey = "coupons.open" }));
        if (_view.Points.Count > 0)
            page.Add(new Card("coupons.points", new Muted("coupons.points_text"), new Table<PointsRow>(_view.Points, PointsColumns, "coupons.empty") { LabelKey = "coupons.points" }));
    }
}
