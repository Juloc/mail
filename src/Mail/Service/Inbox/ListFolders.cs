using Base.Core;
using Base.Service;

namespace Mail.Inbox;

/// <summary>The folders of the person's mailbox with their unread numbers, as the last sync saw them: the five places first, then the labels by name. Only the caller's rows (DATA-03).</summary>
public sealed class ListFolders : Service<None, IReadOnlyList<FolderRow>>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    private const string Sql = """
        select folder_id, name, role, unread from mail_sync where owner_id = $1
        order by case role when 'inbox' then 0 when 'drafts' then 1 when 'sent' then 2 when 'starred' then 3 when 'trash' then 4 else 5 end, name
        """;

    protected override async ValueTask<Result<IReadOnlyList<FolderRow>>> Run(Call<None> c) =>
        (IReadOnlyList<FolderRow>)await c.Sql.QueryAsync(Sql, static r => new FolderRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)), c.Ct, c.UserId);
}
