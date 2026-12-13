using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <param name="Due">The day it is due as <c>yyyy-MM-dd</c>; the empty text clears it and null leaves it as it is.</param>
public sealed record ItemChange(Guid Id, string Title, string Note, bool Done, string? Due = null);

/// <summary>Changes an entry of the person. The statement names the owner (DATA-03): an entry of another person is not found, as if it did not exist.</summary>
[Tool]
public sealed class UpdateItem : Service<ItemChange, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override Error? Validate(ItemChange input) => ItemInput.Clean(input.Title, input.Note, input.Due).Check.Error;

    protected override async ValueTask<Result<None>> Run(Call<ItemChange> c)
    {
        var (title, note, due, dueSet, _) = ItemInput.Clean(c.In.Title, c.In.Note, c.In.Due);
        // an AI's call is recorded with before and after (TOOL-06): the entry as it is now is read in the same transaction; a page's call skips it
        var before = c.Recording ? (await c.Tx.QueryAsync("select title, note, done from sk_items where id = $1 and user_id = $2 and deleted_at is null for update", static r => ItemJson.Shown(r.GetString(0), r.GetString(1), r.GetBoolean(2)), c.Ct, c.In.Id, c.UserId)).FirstOrDefault() : null;
        var changed = await c.Tx.ExecAsync("update sk_items set title = $3, note = $4, done = $5, due = case when $6 then $7::date else due end where id = $1 and user_id = $2 and deleted_at is null", c.Ct, c.In.Id, c.UserId, title, note, c.In.Done, dueSet, due);
        if (changed != 1) return Error.NotFound();
        c.Changed("update", "item", c.In.Id.ToString("D"), before, c.Recording ? ItemJson.Shown(title, note, c.In.Done) : null);
        return new None();
    }
}
