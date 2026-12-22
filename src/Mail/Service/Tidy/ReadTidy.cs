using Base.Core;
using Base.Service;
using Npgsql;

namespace Mail.Tidy;

/// <summary>The tidy page's data in one call: the open proposals (by label, then newest first) and the mails the AI moved by itself in the last seven days (newest first). Only the caller's rows (DATA-01, DATA-03).</summary>
[NoTool("the person's own page of the AI's tidying; the AI never reads what it did to the person's mail through a tool")]
public sealed class ReadTidy(TimeProvider clock) : Service<None, TidyView>
{
    public static readonly TimeSpan Recent = TimeSpan.FromDays(7);
    public const int MaxProposed = 200, MaxMoved = 100;

    public override ServiceInfo Info => new(Op.Read, "mail.write");

    private const string Sql = """
        select t.id, t.account_id, coalesce(nullif(a.name, ''), a.address), t.from_text, t.subject, t.mail_date, t.target_id, coalesce(s.name, t.target_id), t.decided, t.gmail_id
        from mail_tidy t
        join mail_account a on a.id = t.account_id and a.owner_id = t.owner_id
        left join mail_sync s on s.owner_id = t.owner_id and s.account_id = t.account_id and s.folder_id = t.target_id
        where t.owner_id = $1 and t.state = $2 and ($3::timestamptz is null or t.decided >= $3)
        """;

    private static TidyRow Read(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.GetString(9));

    protected override async ValueTask<Result<TidyView>> Run(Call<None> c)
    {
        var proposed = await c.Sql.QueryAsync(Sql + " order by lower(coalesce(s.name, t.target_id)), t.mail_date desc nulls last, t.id limit " + MaxProposed, Read, c.Ct, c.UserId, TidyState.Proposed, (DateTimeOffset?)null);
        var moved = await c.Sql.QueryAsync(Sql + " order by t.decided desc, t.id limit " + MaxMoved, Read, c.Ct, c.UserId, TidyState.Moved, (DateTimeOffset?)(clock.GetUtcNow() - Recent));
        return new TidyView(proposed, moved);
    }
}
