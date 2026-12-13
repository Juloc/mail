using Base.Core;
using Base.Service;
using Npgsql;

namespace Mail.Items;

/// <param name="After">The cursor of the previous page (its <c>next</c>): only entries after it. Null, or a text that is no cursor, is the start of the list.</param>
/// <param name="Limit">How many entries at most; kept between 1 and <see cref="PageRequest.MaxLimit"/>.</param>
/// <param name="Search">Part of a title, or null.</param>
/// <param name="OpenOnly">Only what is not done; null means the person's own setting <c>items.hideDone</c>.</param>
/// <param name="Sort">The column the list is in order of: <c>title</c>, <c>state</c> or <c>created</c>; anything else (or null) is <c>created</c>. Never put into the statement: it picks one of the statements below.</param>
/// <param name="Ascending">The way of the sort; the default is newest first.</param>
public sealed record ItemsQuery(string? After = null, int Limit = PageRequest.DefaultLimit, string? Search = null, bool? OpenOnly = null, string? Sort = null, bool Ascending = false);

/// <param name="Due">The day the entry is due, or null (the timeline shows an entry on it).</param>
public sealed record ItemRow(Guid Id, string Title, string Note, bool Done, DateTimeOffset CreatedAt, DateOnly? Due = null);

/// <summary>The page of entries, and whether only the open ones were asked for (what the filter then shows as chosen).</summary>
public sealed record ItemList(Page<ItemRow> Items, bool OpenOnly);

/// <summary>
/// One bounded page of a person's items, newest first, by cursor (LIST-01): the rows after the last one seen, one more than asked, so the page knows whether there is a next one. Never a count.
/// The search is in the title; "open only" is the question of the request or, without one, the person's own setting. All of it is ONE statement, so the page stays at two trips. The statement names
/// the owner (DATA-03).
/// </summary>
[Tool(Main = true)]
public sealed class ReadItems : Service<ItemsQuery, ItemList>
{
    public override ServiceInfo Info => new(Op.Read, "items.read");

    /// <summary>The sorts the list offers (<see cref="ItemsQuery.Sort"/>): the same keys as the columns of the list.</summary>
    public static readonly string[] Sorts = ["created", "title", "state"];

    // f always has one row (the filter), the join to the entries may find none: then the entry columns are null. The order of the list is a keyset (LIST-01): the sort column and then the id, so a cursor holds both and no row is
    // missed or shown twice. {0} is the test "after the cursor", {1} the order; both come from the fixed table below, never from the request. $2 is the sort value of the cursor (text), $6 its id, $7 whether this is the first page.
    private const string Sql = """
        with f as (select coalesce($5::boolean, (select value = 'true'::jsonb from user_settings where user_id = $1 and key = 'items.hideDone'), false) as open_only)
        select f.open_only, i.id, i.title, i.note, i.done, i.created_at, i.due
        from f left join lateral (
            select id, title, note, done, created_at, due from sk_items
            where user_id = $1 and deleted_at is null and ($7::boolean or {0}) and (not f.open_only or not done) and ($4::text is null or title ilike $4 escape '\')
            order by {1} limit $3) i on true
        order by {2}
        """;

    // the statement of each sort and way: the test after the cursor, the order inside, the order outside. The whole set is written here, so nothing of the request is part of a statement.
    private static readonly Dictionary<(string Sort, bool Asc), string> Statements = Make();

    private static Dictionary<(string, bool), string> Make()
    {
        var all = new Dictionary<(string, bool), string>();
        foreach (var (sort, column, outer) in new[] { ("created", "id", "i.id"), ("title", "title", "i.title"), ("state", "done", "i.done") })
            foreach (var asc in new[] { true, false })
            {
                var dir = asc ? "asc" : "desc";
                var op = asc ? ">" : "<";
                // the first page has no cursor: the value is then only a placeholder of the right type
                var after = sort == "created" ? $"id {op} $6::uuid" : $"({column}, id) {op} ($2::{(sort == "state" ? "boolean" : "text")}, $6::uuid)";
                var order = sort == "created" ? $"id {dir}" : $"{column} {dir}, id {dir}";
                var orderOuter = sort == "created" ? $"i.id {dir}" : $"{outer} {dir}, i.id {dir}";
                all[(sort, asc)] = string.Format(Sql, after, order, orderOuter);
            }
        return all;
    }

    private static (bool OpenOnly, ItemRow? Item) Row(NpgsqlDataReader r) =>
        (r.GetBoolean(0), r.IsDBNull(1) ? null : new ItemRow(r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateOnly>(6)));

    /// <summary>The text between percent signs, with the signs of the pattern itself taken literally.</summary>
    private static string? Pattern(string? search) =>
        string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    /// <summary>The cursor of the row a page ends with: the sort value (none for the creation order, which is the id) and the id.</summary>
    private static string CursorOf(string sort, ItemRow r) => sort switch
    {
        "title" => Cursor.Encode(r.Title, r.Id.ToString("N")),
        "state" => Cursor.Encode(r.Done.ToString().ToLowerInvariant(), r.Id.ToString("N")),     // "true" or "false": what the statement casts back to a boolean
        _ => Cursor.Encode(r.Id),
    };

    private static bool TryAfter(string sort, string? after, out string value, out Guid id)
    {
        (value, id) = ("", Guid.Empty);
        if (sort == "created") return Cursor.TryDecode(after, out id);
        if (!Cursor.TryDecode(after, 2, out var parts) || !Guid.TryParseExact(parts[1], "N", out id)) return false;
        if (sort == "state" && parts[0] is not ("true" or "false")) return false;
        value = parts[0];
        return true;
    }

    protected override async ValueTask<Result<ItemList>> Run(Call<ItemsQuery> c)
    {
        var limit = Math.Clamp(c.In.Limit, 1, PageRequest.MaxLimit);          // a limit is never trusted (LIST-01)
        var sort = Sorts.Contains(c.In.Sort) ? c.In.Sort! : "created";        // a key that is not on the list is the creation order
        var first = !TryAfter(sort, c.In.After, out var value, out var after);   // a text that is no cursor of this sort is the start of the list
        var rows = await c.Sql.QueryAsync(Statements[(sort, c.In.Ascending)], Row, c.Ct, c.UserId, value, limit + 1, Pattern(c.In.Search), c.In.OpenOnly, after, first);
        var items = new List<ItemRow>(rows.Count);
        foreach (var (_, item) in rows) if (item is not null) items.Add(item);
        return new ItemList(Page<ItemRow>.From(items, limit, r => CursorOf(sort, r)), rows[0].OpenOnly);
    }
}
