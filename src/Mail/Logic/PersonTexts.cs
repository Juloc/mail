using System.Text;
using System.Text.Json;
using Base.Ui;
using Base.Web.Settings;

namespace Mail.Logic;

/// <summary>Texts for something told to a person outside a request (a notification): in their language (<c>lang</c>), else German.</summary>
internal static class PersonTexts
{
    /// <summary>"system" and anything unknown read as the default.</summary>
    public static async Task<TextSet> ForAsync(TextCatalog texts, SettingsStore settings, Guid person, CancellationToken ct)
    {
        var all = await settings.GetAllAsync(person, ct);
        if (!all.TryGetValue("lang", out var json)) return texts.For(null);
        try { using var doc = JsonDocument.Parse(json); return texts.For(doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null); }
        catch (JsonException) { return texts.For(null); }
    }

    /// <summary>The text of a key as plain words, each <c>{name}</c> filled.</summary>
    public static string Plain(TextSet set, string key, params (string Name, string Value)[] words)
    {
        var text = System.Net.WebUtility.HtmlDecode(Encoding.UTF8.GetString(set.Get(key)));
        foreach (var (name, value) in words) text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return text;
    }
}
