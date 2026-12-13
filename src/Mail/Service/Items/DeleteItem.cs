using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <summary>What <see cref="DeleteItem"/> would do with these arguments (F4, TOOL-03): the words of the action and the title of the entry, so whoever must approve sees which entry goes.</summary>
public sealed record DeletePreview(string Action, string Title);

/// <summary>
/// Deletes an entry of the person. The statement names the owner (DATA-03). Dangerous, so it is never freed and always asks; the question carries <see cref="PreviewDeleteItem"/>, which says which entry it is. A delete through the tool door is never final (TOOL-06):
/// the whole row goes to the archive of the base (<see cref="Call{TIn}.Archive"/>) and the person restores it from "what my AI did" with <see cref="RestoreItem"/>. The delete of a page (the question page, the bulk delete) is not recorded and stays a delete.
/// </summary>
[Tool(Main = true)]
public sealed class DeleteItem : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write") { Danger = Danger.Dangerous, Preview = typeof(PreviewDeleteItem), Restore = typeof(RestoreItem) };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var rows = await c.Tx.QueryAsync("delete from sk_items where id = $1 and user_id = $2 and deleted_at is null returning id, title, note, done, created_at, due",
            static r => ItemJson.Row(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5)), c.Ct, c.In, c.UserId);
        if (rows.Count != 1) return Error.NotFound();
        c.Archive("item", c.In.ToString("D"), rows[0]);          // a no-op for a page; for an AI's call the row is kept in the same transaction
        return new None();
    }
}

/// <summary>Reads what <see cref="DeleteItem"/> would delete: the title of the person's own entry. A read; the tool door runs it when it refuses the delete for lack of an approval.</summary>
[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewDeleteItem : Service<Guid, DeletePreview>
{
    public override ServiceInfo Info => new(Op.Read, "items.write");

    protected override async ValueTask<Result<DeletePreview>> Run(Call<Guid> c)
    {
        var titles = await c.Sql.QueryAsync("select title from sk_items where id = $1 and user_id = $2 and deleted_at is null", static r => r.GetString(0), c.Ct, c.In, c.UserId);
        return titles.Count == 1 ? new DeletePreview("delete this entry (a copy is kept so it can be restored)", titles[0]) : Error.NotFound();
    }
}
