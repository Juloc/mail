using System.Globalization;
using System.Text.Json.Nodes;

namespace Mail.Items;

/// <summary>An entry as the JSON the base records for an AI's change (before and after, TOOL-06) and keeps in its archive; the archive holds the whole row so <see cref="RestoreItem"/> can put it back.</summary>
internal static class ItemJson
{
    /// <summary>What a person needs to see of an entry (the title, the note, the tick).</summary>
    public static JsonObject Shown(string title, string note, bool done) => new() { ["title"] = title, ["note"] = note, ["done"] = done };

    /// <summary>The whole row, for the archive.</summary>
    public static JsonObject Row(Guid id, string title, string note, bool done, DateTimeOffset createdAt, DateOnly? due) =>
        new() { ["id"] = id.ToString("D"), ["title"] = title, ["note"] = note, ["done"] = done, ["createdAt"] = createdAt.ToString("O", CultureInfo.InvariantCulture), ["due"] = due?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
}
