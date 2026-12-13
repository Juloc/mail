using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <summary>The days a month view asks for, both inside. At most 31 days: a month, never the whole table.</summary>
public sealed record MonthQuery(DateOnly From, DateOnly To);

/// <summary>
/// The entries of a person that are due in a span of days, in the order the timeline shows them (day, open before done, then by id): the one read of the timeline page. ONE statement over the index of
/// the owner and the day, so the page stays at one trip; at most 300 rows come back (a page of the budget's size), which is more than a month of entries a person writes by hand. The statement names the owner (DATA-03). The
/// span is checked here and not trusted from the page (a garbage month in the address is cut by the page, a span that is not a month is refused here).
/// </summary>
[NoTool("the timeline is a page's view; an AI reads the list")]
public sealed class ReadMonthItems : Service<MonthQuery, IReadOnlyList<ItemRow>>
{
    public override ServiceInfo Info => new(Op.Read, "items.read");

    protected override Error? Validate(MonthQuery input)
    {
        var v = new Validator();
        if (input.To < input.From || input.To.DayNumber - input.From.DayNumber >= 31) v.Fail("to", Validator.OutOfRange);
        return v.Error;
    }

    protected override async ValueTask<Result<IReadOnlyList<ItemRow>>> Run(Call<MonthQuery> c) =>
        await c.Sql.QueryAsync("select id, title, note, done, created_at, due from sk_items where user_id = $1 and deleted_at is null and due between $2 and $3 order by due, done, id limit 300",
            static r => new ItemRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateOnly>(5)), c.Ct, c.UserId, c.In.From, c.In.To);
}
