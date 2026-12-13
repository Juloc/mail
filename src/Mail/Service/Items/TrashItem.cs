using Base.Core;
using Base.Data;
using Base.Service;

namespace Mail.Items;

/// <summary>
/// Moves an entry of the person to the bin (decision 484, pattern P4): a step that can be undone needs no question. The row stays for 30 days (<see cref="Bin"/>); the toast's Undo is <see cref="UndoTrashItem"/>. Another person's entry is 404.
/// Not a tool: an AI's delete is <see cref="DeleteItem"/> with its own archive (TOOL-06).
/// </summary>
[NoTool("moving to the bin is the person's own step; an AI's delete is DeleteItem, which keeps a copy")]
public sealed class TrashItem(TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await Bin.DeleteAsync(c.Tx, "sk_items", c.In, c.UserId, clock.GetUtcNow(), c.Ct) ? new None() : Error.NotFound();
}

/// <summary>Takes an entry of the person out of the bin (the Undo of the toast). Only their own entry, and only within 30 days; anything else is 404.</summary>
[NoTool("the person's own Undo")]
public sealed class UndoTrashItem(TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await Bin.RestoreAsync(c.Tx, "sk_items", c.In, c.UserId, clock.GetUtcNow(), c.Ct) ? new None() : Error.NotFound();
}
