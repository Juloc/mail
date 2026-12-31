using System.Collections.Concurrent;
using Base.Data;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mail.Outbox;

/// <summary>
/// Sends the mail that waited long enough (slice F, DECISIONS 38). A row is claimed in a committed statement (<c>sending</c>, one more attempt, when) BEFORE the call, so no two workers take it and a stop of the app leaves a trace.
/// Sent: the row goes. A passing fault: it waits, with growing gaps, for up to <see cref="GiveUpAfter"/> after the first try. A final fault: <c>failed</c> with a reason code and one notice (<see cref="OutboxNotice"/>).
/// Not certain (the connection broke while the mail was handed over, or a row left in <c>sending</c>): nothing is sent before Sent was asked for the Message-ID; not there, it is asked once more <see cref="LookAgain"/> later, and only then
/// the mail goes again. Every row is its own task with time limits, so a mailbox or a mail that hangs holds up no other. Logs only the row's id and the kind of fault, never what is in the mail.
/// The time comes from the <see cref="TimeProvider"/>, so a test needs no waiting: it calls <see cref="RunOnceAsync"/> with a clock set ahead. Without a mailbox factory the worker has nothing to do.
/// </summary>
public sealed class OutboxWorker(DataSources data, IServiceProvider services, OutboxNotice notice, TimeProvider clock, ILogger<OutboxWorker> log) : BackgroundService
{
    /// <summary>How long a mail waits before it leaves: the time of the "Rückgängig".</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);

    /// <summary>How often the worker looks.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);
    public static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(2);

    /// <summary>A row in <c>sending</c> this long is nobody's any more: longer than all the limits of one try together.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>How many rows of one account are worked on at a time.</summary>
    private const int PerAccount = 3;

    // the reason as it is stored: at another server than Gmail "Sent" says nothing about a mail whose answer was lost, so "not certain" has words of its own there
    private static string ReasonSql(string reason) =>
        $"case when {reason} = '{SendReason.Unsure}' and exists (select 1 from mail_account a where a.id = mail_outbox.account_id and a.kind = '{AccountKind.Other}') then '{SendReason.UnsureElsewhere}' else {reason} end";

    public TimeSpan OpenLimit { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan LookLimit { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan SendLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The gap after the n-th try.</summary>
    public static TimeSpan Gap(int attempts) => TimeSpan.FromMinutes(attempts switch { <= 1 => 1, 2 => 5, 3 => 15, 4 => 30, _ => 60 });

    private sealed record Row(Guid Id, Guid Owner, Guid? Account, string Json, byte[][] Files, string MessageId, int Attempts, int Unsure, int Resent, DateTimeOffset FirstTry, DateTimeOffset Started);

    private readonly TimeProvider _time = clock;
    private readonly ConcurrentDictionary<Guid, Guid> _busy = new();          // row -> account

    /// <summary>One round, waited for: how many mails are done (sent, or found in Sent).</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var done = await Task.WhenAll(await BeginRoundAsync(ct));
        await notice.TellAsync(ct);
        return done.Count(x => x);
    }

    /// <summary>Starts a task for every due row that has room; does not wait for them.</summary>
    private async Task<List<Task<bool>>> BeginRoundAsync(CancellationToken ct)
    {
        if (services.GetService<IMailServerFactory>() is not { } factory) return [];
        var now = _time.GetUtcNow();
        // left in "sending" by a process that is gone or by a try that never came back: whether the mail left is not known. Only the age says so, never "older than this process": during an update the old process may still be handing it over
        await data.Write.ExecAsync($"""
            update mail_outbox set state = 'waiting', unsure = greatest(unsure, 1), reason = {ReasonSql($"'{SendReason.Unsure}'")}, due_at = $1, started = null
            where state = 'sending' and (started is null or started <= $2) and not (id = any($3))
            """, ct, now, now - StaleAfter, _busy.Keys.ToArray());
        var due = await data.Write.QueryAsync("""
            select id, account from (
              select id, coalesce(account_id, '00000000-0000-0000-0000-000000000000') as account, due_at,
                     row_number() over (partition by account_id order by due_at, id) as n
              from mail_outbox where state = 'waiting' and due_at <= $1) d
            where n <= $2 order by due_at limit 100
            """, static r => (Id: r.GetGuid(0), Account: r.GetGuid(1)), ct, now, PerAccount);
        var started = new List<Task<bool>>();
        foreach (var (id, account) in due)
        {
            if (_busy.Values.Count(a => a == account) >= PerAccount || !_busy.TryAdd(id, account)) continue;
            started.Add(Task.Run(() => ProcessAsync(factory, id, ct), CancellationToken.None));
        }
        return started;
    }

    private async Task<bool> ProcessAsync(IMailServerFactory factory, Guid id, CancellationToken stop)
    {
        try { return await TryAsync(factory, id, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // the app stops in the middle of this row: written down as "not certain", so the next start asks Sent at once. A process that is killed cannot do this; then the age of the row says it (StaleAfter)
            await data.Write.ExecAsync($"update mail_outbox set state = 'waiting', unsure = 1, reason = {ReasonSql($"'{SendReason.Unsure}'")}, due_at = $2, started = null where id = $1 and state = 'sending'", CancellationToken.None, id, _time.GetUtcNow());
            return false;
        }
        catch (Exception e)
        {
            log.LogWarning("Outbox row {Id}: the step failed ({Kind}).", id, e.GetType().Name);
            return false;
        }
        finally { _busy.TryRemove(id, out _); }
    }

    private async Task<bool> TryAsync(IMailServerFactory factory, Guid id, CancellationToken stop)
    {
        // the claim: committed before anything goes out
        var claimed = await data.Write.QueryAsync("""
            update mail_outbox set state = 'sending', attempts = attempts + 1, started = $2, first_try = coalesce(first_try, $2)
            where id = $1 and state = 'waiting' and due_at <= $2
            returning id, owner_id, account_id, payload::text, files, message_id, attempts, unsure, resent, first_try, started
            """, static r => new Row(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetString(3), r.GetFieldValue<byte[][]>(4), r.GetString(5), r.GetInt32(6), r.GetInt16(7), r.GetInt16(8),
                r.GetFieldValue<DateTimeOffset>(9), r.GetFieldValue<DateTimeOffset>(10)), stop, id, _time.GetUtcNow());
        if (claimed.Count == 0) return false;
        var row = claimed[0];

        if (row.Account is not { } account) { await FailAsync(row, SendReason.NoMailbox); return false; }
        OutgoingMail mail;
        try { mail = OutboxPayload.Unpack(row.Json, row.Files) with { MessageId = row.MessageId }; }
        catch (InvalidOperationException) { await FailAsync(row, SendReason.Broken); return false; }

        IMailServer? server;
        try { server = await WithinAsync(c => factory.OpenAsync(row.Owner, account, c), OpenLimit, stop, late => _ = CloseAsync(late)); }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            var code = (e as MailServerException)?.Code;
            log.LogWarning("Outbox row {Id}: the mailbox could not be opened ({Kind}).", row.Id, code ?? e.GetType().Name);
            // not certain: whatever keeps the mailbox shut, nothing is sent before Sent was asked
            if (row.Unsure > 0) await LaterAsync(row, SendReason.Unsure);
            else if (code is "mail.auth_failed" or "mail.imap_disabled" or "mail.secret_unreadable") await FailAsync(row, SendReason.SignIn);
            else await LaterAsync(row, SendReason.Unreachable);
            return false;
        }
        if (server is null) { await FailAsync(row, SendReason.NoMailbox); return false; }

        try
        {
            if (row.Unsure > 0)
            {
                bool found;
                try { found = await WithinAsync(c => server.WasSentAsync(row.MessageId, c), LookLimit, stop); }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    log.LogWarning("Outbox row {Id}: Sent could not be asked ({Kind}).", row.Id, (e as MailServerException)?.Code ?? e.GetType().Name);
                    await LaterAsync(row, SendReason.Unsure);
                    return false;
                }
                if (found) { await DoneAsync(row); return true; }
                // only Gmail files what it took by itself. Anywhere else an empty Sent says nothing about whether the mail left, so it is not sent again: the person decides
                if (!server.IsGmail) { await FailAsync(row, SendReason.Unsure); return false; }
                if (row.Unsure == 1)
                {
                    await data.Write.ExecAsync("update mail_outbox set state = 'waiting', unsure = 2, reason = 'unsure', due_at = $3, started = null where id = $1 and state = 'sending' and started = $2",
                        CancellationToken.None, row.Id, row.Started, _time.GetUtcNow() + LookAgain);
                    return false;
                }
                // sent again once after such looks, and open again: Sent may not show it, so the person decides instead of more copies going out
                if (Over(row) || row.Resent > 0) { await FailAsync(row, SendReason.Unsure); return false; }
                // asked twice, not there: it goes again. Committed before the call, so a stop from here on is "not certain" again
                if (await data.Write.ExecAsync("update mail_outbox set unsure = 0, resent = resent + 1 where id = $1 and state = 'sending' and started = $2", stop, row.Id, row.Started) == 0) return false;
            }
            try
            {
                await WithinAsync(async c => { await server.SendAsync(mail, c); return true; }, SendLimit, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                // anything that is not sorted (also the time limit) leaves it open
                var fault = e as MailSendException ?? new MailSendException(SendFault.Unsure, SendReason.Unsure, e);
                log.LogWarning("Sending outbox row {Id} failed: {Reason} ({Kind}).", row.Id, fault.Reason, (fault.InnerException ?? fault).GetType().Name);
                if (fault.Fault == SendFault.Final) await FailAsync(row, fault.Reason);
                else if (fault.Fault == SendFault.Passing) await LaterAsync(row, fault.Reason);
                else await UnsureAsync(row);
                return false;
            }
            // the copy in Sent, before the row goes: a stop in between is then found there and the mail is not sent again. The mail has left: a copy that cannot be filed is told in the log, never retried
            try { await WithinAsync(async c => { await server.KeepSentAsync(mail, c); return true; }, LookLimit, stop); }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("Outbox row {Id}: the mail left, but its copy could not be put into Sent ({Kind}).", row.Id, (e as MailServerException)?.Code ?? e.GetType().Name);
            }
            await DoneAsync(row);
            return true;
        }
        finally { await CloseAsync(server); }
    }

    private bool Over(Row row) => _time.GetUtcNow() >= row.FirstTry + GiveUpAfter;

    /// <summary>The next try after the gap, at the latest when the 24 hours end.</summary>
    private DateTimeOffset NextTry(Row row)
    {
        var next = _time.GetUtcNow() + Gap(row.Attempts);
        return Over(row) || next < row.FirstTry + GiveUpAfter ? next : row.FirstTry + GiveUpAfter;
    }

    private async Task DoneAsync(Row row) => await data.Write.ExecAsync("delete from mail_outbox where id = $1", CancellationToken.None, row.Id);

    private async Task LaterAsync(Row row, string reason)
    {
        if (Over(row)) { await FailAsync(row, reason); return; }
        await data.Write.ExecAsync($"update mail_outbox set state = 'waiting', reason = {ReasonSql("$3")}, due_at = $4, started = null where id = $1 and state = 'sending' and started = $2",
            CancellationToken.None, row.Id, row.Started, reason, NextTry(row));
    }

    /// <summary>The mail may have left: Sent is asked after the gap (also past the 24 hours: asking costs nothing and may end it well).</summary>
    private async Task UnsureAsync(Row row) =>
        await data.Write.ExecAsync($"update mail_outbox set state = 'waiting', unsure = 1, reason = {ReasonSql($"'{SendReason.Unsure}'")}, due_at = $3, started = null where id = $1 and state = 'sending' and started = $2",
            CancellationToken.None, row.Id, row.Started, NextTry(row));

    private async Task FailAsync(Row row, string reason)
    {
        await data.Write.ExecAsync($"update mail_outbox set state = 'failed', reason = {ReasonSql("$3")}, started = null where id = $1 and state = 'sending' and started = $2", CancellationToken.None, row.Id, row.Started, reason);
        await notice.TellAsync(CancellationToken.None, row.Id);
    }

    /// <summary>Runs a call to the mail server under a time limit, also one that does not watch its token. A result that comes too late goes to <paramref name="late"/>.</summary>
    private static async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> work, TimeSpan limit, CancellationToken stop, Action<T>? late = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(limit);
        var task = work(cts.Token);
        try { return await task.WaitAsync(cts.Token); }
        catch (OperationCanceledException) when (!task.IsCompleted)
        {
            _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) late?.Invoke(t.Result); else _ = t.Exception; }, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task CloseAsync(IMailServer? server)
    {
        if (server is null) return;
        try { await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception) { /* closing is a courtesy */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, _time);
        var running = new List<Task>();
        try
        {
            do
            {
                try
                {
                    running.RemoveAll(t => t.IsCompleted);
                    running.AddRange(await BeginRoundAsync(stoppingToken));
                    await notice.TellAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("The outbox round failed ({Kind}); it is tried again.", e.GetType().Name); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* the server stops */ }
        finally { await Task.WhenAll(running); }
    }
}
