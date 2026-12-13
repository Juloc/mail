using Base.Core;
using Base.Service;

namespace Mail.Items;

public sealed record DoneChange(Guid Id, bool Done);

/// <summary>
/// Ticks an entry off, or opens it again (the tick of a row of the list). The statement names the owner (DATA-03). It is the example of a tool with an undo (F4, TOOL-03): <see cref="UndoItemDone"/> puts the tick back from the id alone, so the entry's state is
/// changed only when it really changes: a call that would change nothing is the error <c>item.unchanged</c>, never "ok", and the undo can then never flip an entry the tool left as it was. The page treats that error as done.
/// </summary>
[Tool(Main = true)]
public sealed class SetItemDone : Service<DoneChange, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write") { Undo = typeof(UndoItemDone) };

    protected override async ValueTask<Result<None>> Run(Call<DoneChange> c)
    {
        var counts = await c.Tx.QueryAsync("""
            with changed as (update sk_items set done = $3 where id = $1 and user_id = $2 and deleted_at is null and done is distinct from $3 returning 1)
            select (select count(*) from changed), (select count(*) from sk_items where id = $1 and user_id = $2 and deleted_at is null), (select title from sk_items where id = $1 and user_id = $2 and deleted_at is null)
            """, static r => (Changed: r.GetInt64(0), Exists: r.GetInt64(1), Title: r.IsDBNull(2) ? "" : r.GetString(2)), c.Ct, c.In.Id, c.UserId, c.In.Done);
        var (changed, exists, title) = counts[0];
        if (changed != 1) return exists == 1 ? Error.Conflict("item.unchanged", "The entry already is that way.") : Error.NotFound();
        // tells the base what an AI changed (TOOL-06): the tick, before and after
        c.Changed("update", "item", c.In.Id.ToString("D"), c.Recording ? new System.Text.Json.Nodes.JsonObject { ["title"] = title, ["done"] = !c.In.Done } : null, c.Recording ? new System.Text.Json.Nodes.JsonObject { ["title"] = title, ["done"] = c.In.Done } : null);
        return new None();
    }
}

/// <summary>
/// Puts the tick of an entry back to how it was before <see cref="SetItemDone"/> changed it: the other way round (the contract of an undo: one id, safe because the tool changes nothing without saying so). Run by the person from "What my AI did".
/// </summary>
[Tool]
public sealed class UndoItemDone : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var changed = await c.Tx.ExecAsync("update sk_items set done = not done where id = $1 and user_id = $2 and deleted_at is null", c.Ct, c.In, c.UserId);
        return changed == 1 ? new None() : Error.NotFound();
    }
}
