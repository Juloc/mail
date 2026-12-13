using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <summary>The titles an import makes entries of.</summary>
public sealed record NewItems(IReadOnlyList<string> Titles);

/// <summary>
/// Makes several entries of the person at once (the last step of the import assistant): ONE write service, ONE transaction, ONE statement, at most <see cref="ImportLines.Most"/> entries. The input checks
/// itself again (<see cref="ImportLines.Check"/>), whatever the pages before it showed; the statement names the owner (DATA-03). The answer is how many entries were made.
/// </summary>
[NoTool("the import assistant of the page; CreateItem is the tool")]
public sealed class CreateItems : Service<NewItems, int>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override Error? Validate(NewItems input) => ImportLines.Check(input.Titles, "keep");

    protected override async ValueTask<Result<int>> Run(Call<NewItems> c)
    {
        var titles = c.In.Titles.Select(t => ItemInput.Clean(t, "").Title).ToArray();
        var ids = titles.Select(_ => Ids.New()).ToArray();
        return await c.Tx.ExecAsync("insert into sk_items (id, user_id, title) select id, $1, title from unnest($2::uuid[], $3::text[]) as t(id, title)", c.Ct, c.UserId, ids, titles);
    }
}
