using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <summary>One week of the chart: the Monday it starts on, and how many entries made that week are open and done.</summary>
public sealed record WeekCount(DateOnly Start, int Open, int Done);

/// <summary>The numbers of the overview: open, done, made this week, all, and the last eight weeks (the oldest first).</summary>
public sealed record Overview(int Open, int Done, int NewThisWeek, int All, IReadOnlyList<WeekCount> Weeks);

/// <summary>
/// The numbers and the eight weeks of the overview page, in ONE statement that names the owner (DATA-03): the totals and the weeks are one row, so the page keeps its trips. The weeks are
/// counted by the day an entry was made (there is no "done at"), from the Monday seven weeks ago to this Monday; a week without entries is a zero, never a gap. Weeks start on the server's
/// Monday in UTC: an entry made late on Sunday in a far zone may count in the next week, which a chart of eight weeks does not show.
/// </summary>
[NoTool("the numbers of the overview page; ReadItems is the tool")]
public sealed class ReadOverview : Service<None, Overview>
{
    public const int WeeksShown = 8;

    public override ServiceInfo Info => new(Op.Read, "items.read");

    private const string Sql = """
        select count(*) filter (where not done)::int, count(*) filter (where done)::int,
               count(*) filter (where created_at >= date_trunc('week', now()))::int, count(*)::int,
               array(select w.s::date from generate_series(date_trunc('week', now()) - interval '7 weeks', date_trunc('week', now()), interval '1 week') w(s) order by w.s),
               array(select count(i.id) filter (where not i.done)::int from generate_series(date_trunc('week', now()) - interval '7 weeks', date_trunc('week', now()), interval '1 week') w(s)
                     left join sk_items i on i.user_id = $1 and i.deleted_at is null and i.created_at >= w.s and i.created_at < w.s + interval '1 week' group by w.s order by w.s),
               array(select count(i.id) filter (where i.done)::int from generate_series(date_trunc('week', now()) - interval '7 weeks', date_trunc('week', now()), interval '1 week') w(s)
                     left join sk_items i on i.user_id = $1 and i.deleted_at is null and i.created_at >= w.s and i.created_at < w.s + interval '1 week' group by w.s order by w.s)
        from sk_items where user_id = $1 and deleted_at is null
        """;

    protected override async ValueTask<Result<Overview>> Run(Call<None> c)
    {
        var rows = await c.Sql.QueryAsync(Sql, static r =>
        {
            var starts = r.GetFieldValue<DateTime[]>(4);
            var open = r.GetFieldValue<int[]>(5);
            var done = r.GetFieldValue<int[]>(6);
            var weeks = new List<WeekCount>(starts.Length);
            for (var i = 0; i < starts.Length; i++) weeks.Add(new(DateOnly.FromDateTime(starts[i]), open[i], done[i]));
            return new Overview(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), weeks);
        }, c.Ct, c.UserId);
        return rows[0];
    }
}
