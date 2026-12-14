using Base.Core;
using Base.Service;

namespace Mail.Inbox;

/// <summary>The folders of the person's accounts with their unread numbers, as the last sync saw them: grouped by account (by its name), in each the five places first, then the labels by name. Only the caller's rows (DATA-03).</summary>
public sealed class ListFolders : Service<FolderQuery, IReadOnlyList<FolderRow>>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    private const string Sql = """
        select s.folder_id, s.name, s.role, s.unread, s.account_id, coalesce(nullif(a.name, ''), a.address)
        from mail_sync s join mail_account a on a.id = s.account_id and a.owner_id = s.owner_id
        where s.owner_id = $1 and ($2::uuid is null or s.account_id = $2)
        order by lower(a.name), lower(a.address), s.account_id,
          case s.role when 'inbox' then 0 when 'drafts' then 1 when 'sent' then 2 when 'starred' then 3 when 'trash' then 4 else 5 end, s.name
        """;

    protected override async ValueTask<Result<IReadOnlyList<FolderRow>>> Run(Call<FolderQuery> c) =>
        await c.Sql.QueryAsync(Sql, static r => new FolderRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetGuid(4), r.GetString(5)), c.Ct, c.UserId, c.In?.Account);
}
