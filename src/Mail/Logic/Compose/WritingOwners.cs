using System.Collections.Concurrent;
using Base.Data;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Mail.Compose;

/// <summary>
/// Who has a writing window, in memory, so a page of everybody else asks the database nothing (PERF-02: the window is asked for on every page). Filled once at the start; every write of a window adds its owner; the
/// provider takes an owner out again when the database says there is none. One app, one instance.
/// </summary>
public sealed class WritingOwners(NpgsqlDataSource db) : IHostedService
{
    private readonly ConcurrentDictionary<Guid, bool> _owners = new();

    public bool Has(Guid owner) => _owners.ContainsKey(owner);
    public void Add(Guid owner) => _owners[owner] = true;
    public void Remove(Guid owner) => _owners.TryRemove(owner, out _);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var owner in await db.QueryAsync("select owner_id from mail_writing", static r => r.GetGuid(0), cancellationToken)) Add(owner);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
