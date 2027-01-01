using Base.Data;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Workers;

/// <summary>
/// Takes the texts Mail does not keep yet (DECISIONS 71), the newest first over all mailboxes, a few at a time over one connection of its own a mailbox with a rest between, so a person and the sync are not kept waiting. At most
/// <see cref="MostADay"/> a day and mailbox (Gmail stops an account at about 2,500 MB a day by IMAP), a pause that doubles after a refusal; what is kept says where it goes on after a restart.
/// </summary>
public sealed class TextFiller(NpgsqlDataSource db, IServiceProvider services, MailTexts texts, TimeProvider clock, ILogger<TextFiller> log) : BackgroundService
{
    public const long MostADay = 300L * 1024 * 1024;
    public const int AtOnce = 10;
    private const long MostCounted = 2 * 1024 * 1024;          // of a mail with attachments only the text parts are read
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(2), Idle = TimeSpan.FromMinutes(5);

    // one connection a mailbox while there is something to take: newest first goes from mailbox to mailbox, and signing in for every portion would be thousands of sign-ins a day
    private readonly Dictionary<Guid, IMailServer> _open = [];

    /// <summary>One portion; false when there is nothing to take now.</summary>
    public async Task<bool> StepAsync(CancellationToken ct, long mostADay = MostADay)
    {
        if (services.GetService<IMailServerFactory>() is not { } factory) return false;
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var next = await db.QueryAsync($"""
            select h.owner_id, h.account_id from mail_header h join mail_account a on a.id = h.account_id and a.owner_id = h.owner_id
            where a.keep_texts and h.gmail_id <> '' and (a.texts_paused_until is null or a.texts_paused_until <= $1) and (a.texts_day is distinct from $2 or a.texts_bytes < $3)
              and {Access.Holds("a.owner_id")} and not exists (select 1 from mail_text t where t.account_id = h.account_id and t.gmail_id = h.gmail_id)
            order by coalesce(h.arrived, h.date) desc limit 1
            """, static r => (Owner: r.GetGuid(0), Account: r.GetGuid(1)), ct, now, today, mostADay);
        if (next.Count == 0) { await CloseAllAsync(); return false; }
        var (owner, account) = next[0];
        var rows = await db.QueryAsync("""
            select h.folder_id, h.uid, h.gmail_id, h.size from mail_header h
            where h.owner_id = $1 and h.account_id = $2 and h.gmail_id <> '' and not exists (select 1 from mail_text t where t.account_id = h.account_id and t.gmail_id = h.gmail_id)
            order by coalesce(h.arrived, h.date) desc limit 40
            """, static r => (Ref: new ThreadRef(r.GetString(0), (uint)r.GetInt64(1), r.GetString(2)), Size: r.GetInt64(3)), ct, owner, account);
        var batch = rows.DistinctBy(r => r.Ref.GmailId).Take(AtOnce).ToList();
        var refs = batch.Select(b => b.Ref).ToList();
        for (var again = _open.ContainsKey(account); ; again = false)
        {
            try
            {
                if (!_open.TryGetValue(account, out var server))
                {
                    if (await factory.OpenAsync(owner, account, ct) is not { } opened) { await PauseAsync(owner, account, ct); return true; }
                    _open[account] = server = opened;
                }
                await TakeAsync(server, owner, account, refs, ct);
                break;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                await CloseAsync(account);
                if (again) continue;          // it had lain still and was dead: once more over a fresh one
                log.LogInformation("Taking texts of account {Account} pauses: {Code}", account, SyncFailure.Cause(e));
                await PauseAsync(owner, account, ct);
                return true;
            }
        }
        await db.ExecAsync("""
            update mail_account set texts_bytes = case when texts_day = $3 then texts_bytes else 0 end + $4, texts_day = $3, texts_pauses = 0, texts_paused_until = null where owner_id = $1 and id = $2
            """, ct, owner, account, today, batch.Sum(b => Math.Min(b.Size, MostCounted)));
        return true;
    }

    // all at once; when one of them breaks the answer, one after another, and that one is not asked for again
    private async Task TakeAsync(IMailServer server, Guid owner, Guid account, IReadOnlyList<ThreadRef> refs, CancellationToken ct)
    {
        IReadOnlyList<ThreadMail> mails;
        try { mails = await server.ReadThreadAsync(refs, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is not MailServerException && !SyncFailure.IsDeadConnection(e))
        {
            if (refs.Count == 1) { await texts.SkipAsync(owner, account, refs[0].GmailId, ct); return; }
            foreach (var one in refs) await TakeAsync(server, owner, account, [one], ct);
            return;
        }
        foreach (var mail in mails) await texts.PutAsync(owner, account, mail, ct);
        foreach (var gone in refs.Where(r => mails.All(m => m.Header.GmailId != r.GmailId))) await texts.SkipAsync(owner, account, gone.GmailId, ct);
    }

    private Task PauseAsync(Guid owner, Guid account, CancellationToken ct) => db.ExecAsync("""
        update mail_account set texts_paused_until = $3::timestamptz + least(power(2, texts_pauses), 24) * interval '1 hour', texts_pauses = texts_pauses + 1 where owner_id = $1 and id = $2
        """, ct, owner, account, clock.GetUtcNow());

    private async Task CloseAsync(Guid account)
    {
        if (_open.Remove(account, out var server))
        {
            try { await server.DisposeAsync(); }
            catch (Exception e) { log.LogDebug("Closing after taking texts: {Code}", e.GetType().Name); }
        }
    }

    private async Task CloseAllAsync()
    {
        foreach (var account in _open.Keys.ToList()) await CloseAsync(account);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Yield();
            while (!stoppingToken.IsCancellationRequested)
            {
                var more = false;
                try
                {
                    await texts.ForgetEndedAsync(stoppingToken);
                    more = await StepAsync(stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { log.LogWarning("Taking texts failed: {Code}", e.GetType().Name); }
                if (more) await Task.Delay(Rest, clock, stoppingToken);
                else await texts.WaitForNewAsync(Idle, stoppingToken);
            }
        }
        catch (OperationCanceledException) { /* the server stops */ }
        finally { await CloseAllAsync(); }
    }
}
