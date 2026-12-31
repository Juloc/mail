using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Inbox;
using Mail.Places;
using Npgsql;

namespace Mail.Tidy;

// Aufräumen, step 1: the groups a look-through found (DECISIONS 64). Every reading starts with GroupSql.With, so the guards are the same everywhere.

/// <summary>The rows of the services that read groups.</summary>
internal static class GroupRead
{
    public const string Columns = "h.folder_id, h.uid, h.from_text, h.subject, h.date, h.snippet, h.seen, h.starred, h.has_attachments, h.account_id, coalesce(nullif(a.name, ''), a.address), h.gmail_id, h.row_id, coalesce(h.arrived, h.date)";

    public static string Join(string item) => $" join mail_header h on h.owner_id = $1 and h.row_id = {item}.row_id::uuid join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id";

    public static MailRow Row(NpgsqlDataReader r, int at = 0) => new(r.GetString(at), r.GetInt64(at + 1), r.GetString(at + 2), r.GetString(at + 3), r.GetFieldValue<DateTimeOffset>(at + 4), r.GetString(at + 5), r.GetBoolean(at + 6),
        r.GetBoolean(at + 7), r.GetBoolean(at + 8), r.GetGuid(at + 9), r.GetString(at + 10), r.GetString(at + 11), r.GetGuid(at + 12), r.GetFieldValue<DateTimeOffset>(at + 13));

    public const string LookSql = "select state, step, done, total, calls, left_over, error, started, finished from mail_look where owner_id = $1";

    public static LookProgress Look(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6),
        r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8));
}

/// <summary>The eight groups with their number of mails, their target, whether the AI still has to look, and the newest nine mails of each. Only the caller's rows.</summary>
[Tool]
public sealed class ReadTidyGroups(TimeProvider clock) : Service<None, GroupsView>
{
    public const int Examples = 9;

    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    // grp null: the mails of sorts nobody judged yet, only counted
    private static readonly string Sql = GroupSql.With + $"""
        , ranked as (select i.grp, i.row_id, (sum(i.copies) over (partition by i.grp))::int as total, row_number() over (partition by i.grp order by i.at desc, i.gmail_id) as n from item i)
        select r.grp, r.total, {GroupRead.Columns}
        from ranked r {GroupRead.Join("r")}
        where r.n <= {Examples} and (r.grp is not null or r.n = 1)
        order by r.grp, r.n
        """;

    protected override async ValueTask<Result<GroupsView>> Run(Call<None> c)
    {
        var batch = c.Sql.Batch();
        var rows = batch.Add(Sql, static r => (Group: r.IsDBNull(0) ? null : r.GetString(0), Total: r.GetInt32(1), Mail: GroupRead.Row(r, 2)), c.UserId, GroupSql.Cutoff(clock));
        var targets = batch.Add("select grp, target, folder from mail_group_target where owner_id = $1", static r => (Group: r.GetString(0), Target: r.GetString(1), Folder: r.GetString(2)), c.UserId);
        var looks = batch.Add(GroupRead.LookSql, GroupRead.Look, c.UserId);
        await batch.RunAsync(c.Ct);
        var look = looks.Items.Count > 0 ? looks.Items[0] : LookProgress.Never;
        var unjudged = rows.Items.Any(r => r.Group is null);
        var groups = Groups.All.Select(g =>
        {
            var mine = rows.Items.Where(r => r.Group == g).ToList();
            var chosen = targets.Items.FirstOrDefault(t => t.Group == g);
            var target = chosen.Target is null ? Groups.DefaultTarget(g) : new GroupTarget(chosen.Target, chosen.Folder.Length == 0 ? null : chosen.Folder);
            var aiNeeded = !Groups.ByRule.Contains(g) && (unjudged || look.State != LookState.Done || look.Left > 0);
            return new GroupSummary(g, mine.Count == 0 ? 0 : mine[0].Total, target, aiNeeded, [.. mine.Select(r => r.Mail)]);
        }).ToList();
        return new GroupsView(groups, look);
    }
}

/// <summary>The senders of a group, the one with the most mails first: how many are in the group, and when the newest read mail of the sender arrived (not when it was read, which is not known).</summary>
[Tool]
public sealed class ReadTidySenders(TimeProvider clock) : Service<GroupQuery, SendersView>
{
    public const int Most = 500;

    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    private static readonly string Sql = GroupSql.With + $"""
        select i.sender, min(i.from_text), sum(i.copies)::int, min(u.at)
        from item i left join mail_unsubscribe u on u.owner_id = $1 and u.sender = i.sender
        where i.grp = $3
        group by i.sender order by sum(i.copies) desc, i.sender limit {Most + 1}
        """;

    // asked for the listed senders alone, so the mails of all of them are not gone through a second time inside the statement above
    private const string ReadSql = """
        select h.sender, max(greatest(h.arrived, h.date)) from mail_header h
        where h.owner_id = $1 and h.seen and h.sender = any($2)
          and (h.account_id, h.folder_id) not in (select account_id, folder_id from mail_sync where owner_id = $1 and role in ('sent', 'drafts', 'trash', 'junk'))
        group by h.sender
        """;

    protected override Error? Validate(GroupQuery input) => GroupQuery.Check(input.Group);

    protected override async ValueTask<Result<SendersView>> Run(Call<GroupQuery> c)
    {
        var rows = await c.Sql.QueryAsync(Sql, static r => new SenderRow(r.GetString(0), SenderName.Of(r.GetString(1)), r.GetInt32(2), null, r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3)),
            c.Ct, c.UserId, GroupSql.Cutoff(clock), c.In.Group);
        var listed = rows.Take(Most).ToList();
        var read = listed.Count == 0 ? [] : (await c.Sql.QueryAsync(ReadSql, static r => (Sender: r.GetString(0), At: r.GetFieldValue<DateTimeOffset>(1)), c.Ct, c.UserId, listed.Select(x => x.Address).ToArray()))
            .ToDictionary(x => x.Sender, x => (DateTimeOffset?)x.At, StringComparer.Ordinal);
        return new SendersView([.. listed.Select(x => x with { NewestReadArrived = read.GetValueOrDefault(x.Address) })], rows.Count > Most);
    }
}

/// <summary>The mails of a group, or of one sender in it, searched, unread only and in an order, by page number with the total, like the other lists (a page behind the last one is the last one).</summary>
[Tool]
public sealed class ReadTidyMails(TimeProvider clock) : Service<GroupMailQuery, GroupMails>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    // one statement per choice, all made of fixed words: the search alone is a value ($7). The copy's row is joined only where its words are needed
    private static readonly Dictionary<(bool Search, bool Unread, string Order), string> Pages = (
        from search in new[] { false, true }
        from unread in new[] { false, true }
        from order in GroupOrder.All
        select (search, unread, order)).ToDictionary(k => k, k => Sql(k.search, k.unread, k.order));

    private static string Sql(bool search, bool unread, string order)
    {
        var subject = order == GroupOrder.Subject;
        var join = search || subject ? " join mail_header h on h.owner_id = $1 and h.row_id = i.row_id::uuid" : "";
        var where = (unread ? " and not i.seen" : "") + (search ? " and (h.subject ilike $7 or h.snippet ilike $7 or h.from_text ilike $7)" : "");
        var by = order switch { GroupOrder.Oldest => "at, gmail_id", GroupOrder.Subject => "subject, at desc, gmail_id", _ => "at desc, gmail_id" };
        var chosen = $", chosen as (select i.row_id, i.at, i.gmail_id{(subject ? ", lower(h.subject) as subject" : "")} from item i{join} where i.grp = $3 and ($4::text is null or i.sender = $4){where})";
        // one statement, also for a page behind the last one (which is then the last): the total first, the rows of the page from it
        return GroupSql.With + chosen + $"""

            , counted as (select count(*)::bigint as total from chosen)
            select (select total from counted), {GroupRead.Columns}
            from (select * from chosen order by {by}
                  limit $5 offset (select (least($6::bigint, greatest(1, (total + $5 - 1) / $5)) - 1) * $5 from counted)) p {GroupRead.Join("p")}
            order by {string.Join(", ", by.Split(", ").Select(x => "p." + x))}
            """;
    }

    protected override Error? Validate(GroupMailQuery input) => GroupQuery.Check(input.Group);

    protected override async ValueTask<Result<GroupMails>> Run(Call<GroupMailQuery> c)
    {
        var limit = Math.Clamp(c.In.Limit, 1, PageRequest.MaxLimit);                       // a limit is never trusted (LIST-01)
        var number = Math.Clamp(c.In.Page, 1, 100_000);
        var sender = string.IsNullOrWhiteSpace(c.In.Sender) ? null : c.In.Sender.Trim().ToLowerInvariant();
        var search = GroupMailQuery.Cut(c.In.Search);
        List<object?> values = [c.UserId, GroupSql.Cutoff(clock), c.In.Group, sender, limit, number];
        if (search.Length > 0) values.Add("%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");          // the wildcards are letters of the search
        var rows = await c.Sql.QueryAsync(Pages[(search.Length > 0, c.In.Unread, GroupOrder.Of(c.In.Order))], static r => (Total: r.GetInt64(0), Mail: GroupRead.Row(r, 1)), c.Ct, [.. values]);
        var total = rows.Count == 0 ? 0 : rows[0].Total;
        return new GroupMails([.. rows.Select(r => r.Mail)], total, (int)Math.Min(number, Math.Max(1, (total + limit - 1) / limit)));
    }
}
