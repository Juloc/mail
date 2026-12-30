using Base.Core;
using Base.Data;
using Base.Web;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Npgsql;

namespace Mail.Tidy;

/// <summary>What one round did, for the log and the tests: only numbers.</summary>
public sealed record TidyResult(int Calls, int Moved, int Proposed, int Kept)
{
    public static readonly TidyResult None = new(0, 0, 0, 0);
    public static TidyResult operator +(TidyResult a, TidyResult b) => new(a.Calls + b.Calls, a.Moved + b.Moved, a.Proposed + b.Proposed, a.Kept + b.Kept);
}

/// <summary>
/// S2, the AI sorts new inbox mail into the person's EXISTING labels (DECISIONS 26). One round, for everybody:
/// the watermark of an account that is not off is set once to the newest inbox UID of the cache (the old history is never sorted), and cleared when the level is off again;
/// per person with such an account: at most <see cref="MaxMails"/> inbox mails above the watermark that were never decided about (no <c>mail_tidy</c> row for their Gmail id, in any state) and that nobody brought into the inbox (<c>mail_tidy_leave</c>), ONE call of <see cref="ITidyAi"/> with the labels of the account and per mail only its head (sender, subject, snippet),
/// at most <see cref="DailyCalls"/> calls a day (counted in <c>mail_tidy_call</c>). Level <c>off</c> asks and moves nothing; <c>review</c> stores proposals; <c>auto</c> moves at once, after the level was read AGAIN. A folder that is not one of the
/// account's labels is never used. Logs only codes, counts and roles (never an address, a subject, a snippet or the AI's words). Every statement names its owner (DATA-01, DATA-03).
/// </summary>
public sealed class TidyRound(NpgsqlDataSource db, IMailServerFactory factory, SyncRound round, ITidyAi ai, TimeProvider clock, ILogger<TidyRound> log)
{
    public const int MaxMails = 40, DailyCalls = 8, MaxTokens = 1500;

    private sealed record Candidate(Guid Account, long Uid, string GmailId, string From, string Subject, string Snippet, DateTimeOffset Date);

    public async Task<TidyResult> RunAsync(CancellationToken ct)
    {
        await db.ExecAsync("update mail_account set tidy_from_uid = null where cleanup = 'off' and tidy_from_uid is not null", ct);
        // the first time a level other than off is seen: from the newest inbox mail the cache holds, and only when the inbox has been synced (else the whole history would count as new)
        await db.ExecAsync("""
            update mail_account a set tidy_from_uid = (select s.last_uid from mail_sync s where s.owner_id = a.owner_id and s.account_id = a.id and s.role = 'inbox' and s.synced_at is not null limit 1)
            where a.cleanup <> 'off' and a.tidy_from_uid is null
            """, ct);
        await TidyMenu.RefreshAsync(db, ct);
        var total = TidyResult.None;
        foreach (var owner in await db.QueryAsync($"select distinct owner_id from mail_account where cleanup <> 'off' and tidy_from_uid is not null and {Access.Holds("mail_account.owner_id")} order by owner_id", static r => r.GetGuid(0), ct))
        {
            ct.ThrowIfCancellationRequested();
            try { total += await PersonAsync(owner, ct); }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The tidy round of a person failed: {Cause}.", SyncFailure.Cause(e)); }
        }
        if (total.Calls > 0) log.LogInformation("Tidy round: {Calls} AI calls, {Moved} moved, {Proposed} proposed, {Kept} kept.", total.Calls, total.Moved, total.Proposed, total.Kept);
        return total;
    }

    private async Task<TidyResult> PersonAsync(Guid owner, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var used = (await db.QueryAsync("select count(*)::int from mail_tidy_call where owner_id = $1 and made >= $2", static r => r.GetInt32(0), ct, owner, dayStart))[0];
        if (used >= DailyCalls) { log.LogDebug("Tidy: the daily budget of AI calls is used."); return TidyResult.None; }

        var labelsOf = new List<IReadOnlyList<TidyLabel>>();
        var accountOf = new List<Guid>();
        var mails = new List<Candidate>();
        var asked = new List<TidyMail>();
        foreach (var account in await db.QueryAsync("select id, tidy_from_uid from mail_account where owner_id = $1 and cleanup <> 'off' and tidy_from_uid is not null order by id", static r => (r.GetGuid(0), r.GetInt64(1)), ct, owner))
        {
            if (mails.Count >= MaxMails) break;
            var labels = await db.QueryAsync("select folder_id, name from mail_sync where owner_id = $1 and account_id = $2 and role = 'label' order by name, folder_id", static r => new TidyLabel(r.GetString(0), r.GetString(1)), ct, owner, account.Item1);
            if (labels.Count == 0) continue;           // nothing to sort into
            var rows = await db.QueryAsync("""
                select h.uid, h.gmail_id, h.from_text, h.subject, h.snippet, h.date
                from mail_header h join mail_sync s on s.account_id = h.account_id and s.folder_id = h.folder_id and s.owner_id = h.owner_id and s.role = 'inbox'
                where h.owner_id = $1 and h.account_id = $2 and h.uid > $3 and h.gmail_id <> ''          -- a mail without an id is never moved (DECISIONS 36), so it is not asked about
                  and not exists (select 1 from mail_tidy t where t.account_id = h.account_id and (t.uid = h.uid or (t.gmail_id <> '' and t.gmail_id = h.gmail_id)))          -- decided once, whatever its number is now
                  and not exists (select 1 from mail_tidy_leave l where l.account_id = h.account_id and l.gmail_id = h.gmail_id)          -- brought into the inbox by the person (or with their press)
                order by h.uid limit $4
                """, static r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)), ct, owner, account.Item1, account.Item2, MaxMails - mails.Count);
            if (rows.Count == 0) continue;
            labelsOf.Add(labels);
            accountOf.Add(account.Item1);
            foreach (var r in rows)
            {
                mails.Add(new Candidate(account.Item1, r.Item1, r.Item2, r.Item3, r.Item4, r.Item5, r.Item6));
                asked.Add(new TidyMail(mails.Count, labelsOf.Count, r.Item3, r.Item4, r.Item5));
            }
        }
        if (mails.Count == 0) return TidyResult.None;

        var answer = await ai.AskAsync(owner, TidyAnswer.Prompt, TidyAnswer.Text(labelsOf, asked), MaxTokens, ct);
        if (!answer.Ok)
        {
            // ai_off and ai_limit never reached the hub: they do not use up Mail's own budget. Silent otherwise: only the code is logged.
            log.LogDebug("Tidy: the AI gave {Code}.", answer.Error!.Code);
            if (answer.Error.Code is not (AiCodes.Off or AiCodes.Limit)) await RecordCallAsync(owner, ct);
            return TidyResult.None with { Calls = answer.Error.Code is AiCodes.Off or AiCodes.Limit ? 0 : 1 };
        }
        await RecordCallAsync(owner, ct);

        int moved = 0, proposed = 0, kept = 0;
        foreach (var byAccount in AnswersOf(TidyAnswer.Parse(answer.Value, asked, labelsOf), asked).GroupBy(a => accountOf[a.Mail.Account - 1]))
        {
            // the level is read AGAIN: it may have been switched off (or to review) while the AI thought
            var level = (await db.QueryAsync("select cleanup from mail_account where owner_id = $1 and id = $2", static r => r.GetString(0), ct, owner, byAccount.Key)).FirstOrDefault();
            if (level is null or Cleanup.Off) { log.LogDebug("Tidy: the level is off now, nothing is stored or moved."); continue; }
            IMailServer? server = null;
            try
            {
                var inbox = (await db.QueryAsync("select folder_id from mail_sync where owner_id = $1 and account_id = $2 and role = 'inbox'", static r => r.GetString(0), ct, owner, byAccount.Key)).FirstOrDefault();
                foreach (var a in byAccount)
                {
                    var c = mails[a.Mail.Number - 1];
                    if (a.Choice.Folder is null) { await StoreAsync(owner, c, "", TidyState.Kept, ct); kept++; continue; }
                    if (level == Cleanup.Review) { await StoreAsync(owner, c, a.Choice.Folder, TidyState.Proposed, ct); proposed++; continue; }
                    if (inbox is null) continue;
                    server ??= await factory.OpenAsync(owner, byAccount.Key, ct);
                    if (server is null) { log.LogDebug("Tidy: the mailbox is not connected."); break; }
                    // nobody looks at this move before it happens: the mail the AI judged is moved by its id, never by its number (DECISIONS 36)
                    var route = new Organizer.Route(db, owner, byAccount.Key, inbox, a.Choice.Folder);
                    using var held = await Organizer.HoldAsync(round, db, owner, byAccount.Key, [c.GmailId], [inbox, a.Choice.Folder], ct);
                    Organizer.Moving done;
                    try { done = await Organizer.MoveMailsAsync(server, route, [c.GmailId], static _ => Organizer.CleanUpStep, ct); }
                    catch (Exception e) when (!SyncFailure.IsStop(e, ct))
                    {
                        log.LogWarning("A tidy move failed: {Cause}.", SyncFailure.Cause(e));
                        // the server may have done it all the same: a new connection looks, and what is in the label is written down with its Undo
                        await server.DisposeAsync();
                        server = null;
                        if (await LookAfterAsync(route, c.GmailId, ct) is not { } found) continue;
                        done = found;
                    }
                    if (done.Ours.TryGetValue(c.GmailId, out var labels))
                    {
                        await StoreAsync(owner, c, a.Choice.Folder, TidyState.Moved, ct, labels);
                        await db.ExecAsync(Organizer.ForgetSql, ct, owner, byAccount.Key, inbox, new[] { c.GmailId });
                        await db.ExecAsync("delete from mail_move_try where owner_id = $1 and account_id = $2 and step = $3 and gmail_id = $4", ct, owner, byAccount.Key, Organizer.CleanUpStep, c.GmailId);
                        moved++;
                    }
                    else if (done.Already.Count + done.Gone.Count > 0)
                    {
                        // somebody filed or removed it meanwhile: decided, and never judged again
                        log.LogWarning("A tidy move was left out: the mail is not in the inbox any more.");
                        await StoreAsync(owner, c, "", TidyState.Kept, ct);
                    }
                }
            }
            finally { if (server is not null) await server.DisposeAsync(); }
        }
        return new TidyResult(1, moved, proposed, kept);
    }

    private static IEnumerable<(TidyMail Mail, TidyChoice Choice)> AnswersOf(IReadOnlyList<TidyChoice> choices, IReadOnlyList<TidyMail> asked) =>
        choices.Select(c => (asked[c.Number - 1], c));

    private Task RecordCallAsync(Guid owner, CancellationToken ct) =>
        db.ExecAsync("insert into mail_tidy_call (owner_id, made) values ($1, $2)", ct, owner, clock.GetUtcNow());

    /// <summary>After a move that failed: whether this round moved the mail all the same (it is not in the inbox and is in the label). Null when it did not, or the mailbox does not answer.</summary>
    private async Task<Organizer.Moving?> LookAfterAsync(Organizer.Route route, string gmailId, CancellationToken ct)
    {
        try
        {
            await using var server = await factory.OpenAsync(route.Owner, route.Account, ct);
            if (server is null || (await server.FindAsync(route.From, [gmailId], ct)).Count > 0) return null;
            var found = new Organizer.Moving();
            await Organizer.LookAsync(found, server, route, [gmailId], static _ => Organizer.CleanUpStep, ct);
            return found.Earlier.Count > 0 ? found : null;
        }
        catch (Exception e) when (!SyncFailure.IsStop(e, ct))
        {
            log.LogWarning("A failed tidy move could not be checked: {Cause}.", SyncFailure.Cause(e));
            return null;
        }
    }

    private Task<int> StoreAsync(Guid owner, Candidate c, string target, string state, CancellationToken ct, string[]? labels = null) =>
        db.ExecAsync("""
            insert into mail_tidy (id, owner_id, account_id, uid, gmail_id, target_id, from_text, subject, mail_date, state, made, decided, labels)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
            on conflict (account_id, uid) do nothing
            """, ct, Ids.New(), owner, c.Account, c.Uid, c.GmailId, target, c.From, c.Subject, c.Date, state, clock.GetUtcNow(), state == TidyState.Proposed ? null : (DateTimeOffset?)clock.GetUtcNow(), labels ?? []);
}
