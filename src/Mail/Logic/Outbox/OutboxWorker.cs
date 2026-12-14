using Base.Data;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mail.Outbox;

/// <summary>
/// Sends the mail that waited long enough (slice F). Every <see cref="Tick"/> it takes the due rows, sends each through the account of its row and deletes the row after it was sent. A failure marks the row
/// <c>failed</c> with a fixed code and logs only the row's id and the kind of fault, never what is in the mail. The time comes from the <see cref="TimeProvider"/> (the delay of ten seconds and the tick of two), so a test needs no waiting:
/// it calls <see cref="RunOnceAsync"/> with a clock set ahead. The mailbox factory comes from slice A; without it the worker has nothing to do.
/// </summary>
public sealed class OutboxWorker(DataSources data, IServiceProvider services, TimeProvider clock, ILogger<OutboxWorker> log) : BackgroundService
{
    /// <summary>How long a mail waits before it leaves: the time of the "Rückgängig".</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    /// <summary>How often the worker looks.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    private sealed record Row(Guid Id, Guid Owner, Guid? Account, string Json, byte[][] Files);

    /// <summary>One round: how many mails were sent.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (services.GetService<IMailServerFactory>() is not { } factory) return 0;
        var rows = await data.Write.QueryAsync("select id, owner_id, account_id, payload::text, files from mail_outbox where state = 'waiting' and due_at <= $1 order by due_at limit 50",
            r => new Row(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetString(3), r.GetFieldValue<byte[][]>(4)), ct, clock.GetUtcNow());
        var sent = 0;
        foreach (var owner in rows.GroupBy(r => (r.Owner, r.Account)))
        {
            IMailServer? server = null;
            try { if (owner.Key.Account is { } account) server = await factory.OpenAsync(owner.Key.Owner, account, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("The mailbox could not be opened ({Kind}).", e.GetType().Name); }
            await using (server)
            {
                foreach (var row in owner)
                {
                    if (server is null) { await FailAsync(row.Id, "not_connected", ct); continue; }
                    try
                    {
                        await server.SendAsync(OutboxPayload.Unpack(row.Json, row.Files), ct);
                        await data.Write.ExecAsync("delete from mail_outbox where id = $1", ct, row.Id);
                        sent++;
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log.LogWarning("Sending outbox row {Id} failed ({Kind}).", row.Id, e.GetType().Name);
                        await FailAsync(row.Id, "send_failed", ct);
                    }
                }
            }
        }
        return sent;
    }

    private Task FailAsync(Guid id, string code, CancellationToken ct) =>
        data.Write.ExecAsync("update mail_outbox set state = 'failed', error = $2 where id = $1", ct, id, code);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, clock);
        try
        {
            do
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("The outbox round failed ({Kind}); it is tried again.", e.GetType().Name); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* the server stops */ }
    }
}
