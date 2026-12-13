using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <param name="Due">The day it is due as <c>yyyy-MM-dd</c>, or null.</param>
public sealed record NewItem(string Title, string Note, bool Done = false, string? Due = null);

/// <summary>
/// Writes one entry of the person (one call, one transaction). The input checks itself before anything is asked of the database (<see cref="ItemInput"/>). The statement names the owner (DATA-03).
/// </summary>
[Tool(Main = true)]
public sealed class CreateItem : Service<NewItem, Guid>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override Error? Validate(NewItem input) => ItemInput.Clean(input.Title, input.Note, input.Due).Check.Error;

    protected override async ValueTask<Result<Guid>> Run(Call<NewItem> c)
    {
        var (title, note, due, _, _) = ItemInput.Clean(c.In.Title, c.In.Note, c.In.Due);
        var id = Ids.New();
        await c.Tx.ExecAsync("insert into sk_items (id, user_id, title, note, done, due) values ($1, $2, $3, $4, $5, $6)", c.Ct, id, c.UserId, title, note, c.In.Done, due);
        c.Changed("create", "item", id.ToString("D"), null, c.Recording ? ItemJson.Shown(title, note, c.In.Done) : null);          // tells the base what an AI changed (TOOL-06); a page's call records nothing
        return id;
    }
}
