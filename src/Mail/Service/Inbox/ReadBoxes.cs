using Base.Core;
using Base.Service;

namespace Mail.Inbox;

/// <summary>Reads the person's accounts and folders into the menu's memory (an address of a folder the memory does not know yet, the page "Konten"). Only the caller's rows (DATA-03).</summary>
[NoTool("the person's own menu")]
public sealed class ReadBoxes : Service<None, None>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        BoxMenu.Set(c.UserId, await c.Sql.QueryAsync(BoxMenu.Sql, BoxMenu.Read, c.Ct, c.UserId));
        return new None();
    }
}
