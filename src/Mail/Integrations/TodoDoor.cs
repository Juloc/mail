using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Base.Accounts;
using Base.Data;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Tasks;

/// <summary>What Mail sends To-Do as a task (<c>POST /api/v1/items</c>, scope <c>deliver</c>): <c>Ref</c> is the mail's own id, so a repeat of the same press answers the same item.</summary>
public sealed record TodoTask(string Sub, string Ref, string Title, string? DueOn = null, string? Note = null);

/// <summary>How To-Do's door answered, as a fixed code (its own words are never read or shown).</summary>
public enum TodoSend { Created, Existing, NoPerson, RefTaken, Refused, Invalid, Failed }

/// <summary>The result of one send: the code and, when To-Do made or knew the item, its id.</summary>
public sealed record TodoSent(TodoSend Status, string? Id = null);

/// <summary>
/// The one lookup of the connection to To-Do: the connection of another app that holds the scope <c>deliver</c> (the first one), with its key. The key goes only to that connection's own address (<see cref="AppConnection.Base"/>). No setting
/// for To-Do's address: the administrator's connect (Settings, Connections) is the whole setup.
/// </summary>
public sealed class TodoLink(NpgsqlDataSource db, AppConnections connections)
{
    public const string Scope = "deliver";

    public async Task<AppConnection?> FindAsync(CancellationToken ct)
    {
        var rows = await db.QueryAsync(AppConnectionStore.ListSql, AppConnectionStore.Read, ct);
        var row = rows.FirstOrDefault(r => r.Kind == ConnectionKind.App && r.Scopes.Contains(Scope));
        return row is null ? null : await connections.GetAsync(row.Origin, ct);
    }
}

/// <summary>
/// To-Do's door, as a small client (DECISIONS 28): the key goes only to the connection's own address, as a bearer; no redirect is followed; the whole call has a time limit of 10 seconds. Only the status code is logged, never the key,
/// the title or the note. A test hands it an <see cref="HttpClient"/> with its own handler.
/// </summary>
public sealed class TodoDoor(HttpClient http, ILogger<TodoDoor> log)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>The client the app uses: no redirect, a time limit.</summary>
    public static HttpClient NewClient() => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Limit };

    public async Task<TodoSent> SendAsync(AppConnection link, TodoTask task, CancellationToken ct)
    {
        if (!Uri.TryCreate(link.Base.TrimEnd('/') + "/api/v1/items", UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || string.IsNullOrEmpty(link.Key))
            return new(TodoSend.Failed);
        var body = new Dictionary<string, string> { ["sub"] = task.Sub, ["ref"] = task.Ref, ["title"] = task.Title };
        if (task.DueOn is not null) body["dueOn"] = task.DueOn;
        if (task.Note is not null) body["note"] = task.Note;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await http.SendAsync(req, ct);
            log.LogInformation("To-Do's door answered {Status}", (int)res.StatusCode);
            switch (res.StatusCode)
            {
                case HttpStatusCode.OK or HttpStatusCode.Created:
                    var text = await res.Content.ReadAsStringAsync(ct);
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        var id = doc.RootElement.TryGetProperty("id", out var i) ? i.ToString() : null;
                        var created = !doc.RootElement.TryGetProperty("created", out var c) || c.ValueKind != JsonValueKind.False;
                        return new(created ? TodoSend.Created : TodoSend.Existing, id);
                    }
                    catch (JsonException) { return new(TodoSend.Failed); }
                case HttpStatusCode.NotFound: return new(TodoSend.NoPerson);
                case HttpStatusCode.Conflict: return new(TodoSend.RefTaken);
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden: return new(TodoSend.Refused);
                case HttpStatusCode.BadRequest: return new(TodoSend.Invalid);
                default: return new(TodoSend.Failed);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            log.LogWarning("To-Do's door did not answer ({Kind})", e.GetType().Name);
            return new(TodoSend.Failed);
        }
    }
}
