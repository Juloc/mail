using System.Globalization;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Service;

namespace Mail.Items;

/// <summary>
/// Puts an entry back that an AI deleted through <see cref="DeleteItem"/> (TOOL-06): the person presses Restore on "what my AI did", and this service runs as them with their own session. It writes the archived row for the caller with its old id; when an entry with
/// that id exists again the answer is the error <c>item.exists</c> and nothing is written. Never a tool: an AI does not restore for itself.
/// </summary>
[NoTool("the person restores what an AI deleted, from the page \"what my AI did\" (TOOL-06)")]
public sealed class RestoreItem : Service<AiArchived, None>
{
    public override ServiceInfo Info => new(Op.Write, "items.write");

    protected override Error? Validate(AiArchived input) => input.Entity == "item" ? null : Error.Invalid("item.not_an_item", "The archived row is not an entry.");

    protected override async ValueTask<Result<None>> Run(Call<AiArchived> c)
    {
        JsonNode? row;
        try { row = JsonNode.Parse(c.In.Json); }
        catch (System.Text.Json.JsonException) { return Error.Invalid("item.not_an_item", "The archived row is not an entry."); }
        if (row is not JsonObject o || !Guid.TryParse((string?)o["id"], out var id) || (string?)o["title"] is not { } title || !DateTimeOffset.TryParse((string?)o["createdAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
            return Error.Invalid("item.not_an_item", "The archived row is not an entry.");
        var inserted = await c.Tx.ExecAsync("insert into sk_items (id, user_id, title, note, done, created_at, due) values ($1, $2, $3, $4, $5, $6, $7::date) on conflict (id) do nothing", c.Ct,
            id, c.UserId, title, (string?)o["note"] ?? "", (bool?)o["done"] ?? false, created, DateOnly.TryParseExact((string?)o["due"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due) ? due : null);
        return inserted == 1 ? new None() : Error.Conflict("item.exists", "An entry with this id exists again.");
    }
}
