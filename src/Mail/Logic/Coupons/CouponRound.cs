using Base.Core;
using Base.Data;
using Base.Web;
using Mail.Data.Mailbox;
using Mail.Places;
using Mail.Sync;
using Mail.Tools;
using Npgsql;

namespace Mail.Coupons;

/// <summary>What one round did, for the log and the tests: only numbers.</summary>
public sealed record CouponResult(int Calls, int Asked, int Stored)
{
    public static readonly CouponResult None = new(0, 0, 0);
    public static CouponResult operator +(CouponResult a, CouponResult b) => new(a.Calls + b.Calls, a.Asked + b.Asked, a.Stored + b.Stored);
}

/// <summary>
/// S3, the AI makes a coupon list from offer mails (DECISIONS 27). One round, for everybody. Per mailbox two sources, both off by default: one label folder of the account (<c>coupon_folder</c>) and Gmail's tab "Werbung" (<c>coupon_promos</c>).
/// Both off: nothing is read and no AI call is made. The watermarks (the newest UID of the label when it was first seen, the moment the tab was switched on) keep the old history out: only mail that arrives after the switch-on counts.
/// Per person: at most <see cref="MaxMails"/> mails a round that are not in <c>mail_coupon_seen</c>, ONE call of <see cref="ICouponAi"/> with per mail only the shop or sender name, the subject, the day and the plain text cut to
/// <see cref="CouponAnswer.MaxText"/> characters; at most <see cref="DailyCalls"/> calls a day (counted in <c>mail_coupon_call</c>). Mails are read with the mail server's read-only access (never marked read), no link is followed, nothing is logged in.
/// Logs only codes and counts (never a shop, a code, a subject or the AI's words). Every statement names its owner (DATA-01, DATA-03).
/// </summary>
public sealed class CouponRound(NpgsqlDataSource db, IMailServerFactory factory, ICouponAi ai, TimeProvider clock, ILogger<CouponRound> log)
{
    public const int MaxMails = 15, DailyCalls = 4, MaxTokens = 2500;
    public const string PromoQuery = "category:promotions newer_than:2d";
    private const int PromoWindow = 40;
    /// <summary>The label source is on and its watermark belongs to the folder that is chosen now (a folder changed but not yet marked is not read).</summary>
    private const string LabelOn = "(coupon_folder <> '' and coupon_from_uid is not null and coupon_mark_folder = coupon_folder)";

    private sealed record Candidate(Guid Account, string Folder, long Uid, string GmailId, string From, string Subject, DateTimeOffset Date);
    private sealed record Read(Candidate C, string Text);

    public async Task<CouponResult> RunAsync(CancellationToken ct)
    {
        await SetMarksAsync(ct);
        await CouponMenu.RefreshAsync(db, ct);
        var total = CouponResult.None;
        foreach (var owner in await db.QueryAsync("select distinct owner_id from mail_account where (" + LabelOn + " or (coupon_promos and coupon_since is not null)) and " + Access.Holds("mail_account.owner_id") + " order by owner_id", static r => r.GetGuid(0), ct))
        {
            ct.ThrowIfCancellationRequested();
            try { total += await PersonAsync(owner, ct); }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The coupon round of a person failed: {Cause}.", SyncFailure.Cause(e)); }
        }
        if (total.Calls > 0) log.LogInformation("Coupon round: {Calls} AI calls, {Asked} mails asked, {Stored} finds stored.", total.Calls, total.Asked, total.Stored);
        return total;
    }

    /// <summary>The watermarks: cleared when a source is off again (switching on later starts anew), set the first time a source is seen.</summary>
    private async Task SetMarksAsync(CancellationToken ct)
    {
        await db.ExecAsync("update mail_account set coupon_from_uid = null, coupon_mark_folder = '' where coupon_folder = '' and (coupon_from_uid is not null or coupon_mark_folder <> '')", ct);
        await db.ExecAsync("update mail_account set coupon_since = null where not coupon_promos and coupon_since is not null", ct);
        await db.ExecAsync("update mail_account set coupon_since = $1 where coupon_promos and coupon_since is null", ct, clock.GetUtcNow());
        // the label: from the newest UID the cache holds, and only when that folder has been synced (else the whole history would count as new); a changed folder starts anew
        await db.ExecAsync("""
            update mail_account a set coupon_from_uid = s.last_uid, coupon_mark_folder = a.coupon_folder
            from mail_sync s
            where s.owner_id = a.owner_id and s.account_id = a.id and s.folder_id = a.coupon_folder and s.role = 'label' and s.synced_at is not null
              and a.coupon_folder <> '' and (a.coupon_from_uid is null or a.coupon_mark_folder <> a.coupon_folder)
            """, ct);
    }

    private async Task<CouponResult> PersonAsync(Guid owner, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var used = (await db.QueryAsync("select count(*)::int from mail_coupon_call where owner_id = $1 and made >= $2", static r => r.GetInt32(0), ct, owner, dayStart))[0];
        if (used >= DailyCalls) { log.LogDebug("Coupons: the daily budget of AI calls is used."); return CouponResult.None; }

        var reads = new List<Read>();
        var taken = new HashSet<(Guid, string)>();
        foreach (var a in await db.QueryAsync(
            "select id, case when " + LabelOn + " then coupon_folder else '' end, coupon_from_uid, case when coupon_promos then coupon_since end " +
            "from mail_account where owner_id = $1 and (" + LabelOn + " or (coupon_promos and coupon_since is not null)) order by id",
            static r => (Id: r.GetGuid(0), Folder: r.GetString(1), FromUid: r.IsDBNull(2) ? 0L : r.GetInt64(2), Since: r.IsDBNull(3) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(3)), ct, owner))
        {
            if (reads.Count >= MaxMails) break;
            var candidates = new List<Candidate>();
            if (a.Folder.Length > 0)
                candidates.AddRange(await db.QueryAsync("""
                    select h.folder_id, h.uid, h.gmail_id, h.from_text, h.subject, h.date
                    from mail_header h
                    where h.owner_id = $1 and h.account_id = $2 and h.folder_id = $3 and h.uid > $4
                      and not exists (select 1 from mail_coupon_seen s where s.account_id = h.account_id and s.gmail_id = case when h.gmail_id <> '' then h.gmail_id else h.folder_id || ':' || h.uid end)
                    order by h.uid limit $5
                    """, r => new Candidate(a.Id, r.GetString(0), r.GetInt64(1), IdOf(r.GetString(2), r.GetString(0), r.GetInt64(1)), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)), ct, owner, a.Id, a.Folder, a.FromUid, MaxMails - reads.Count));
            IMailServer? server = null;
            try
            {
                if (a.Since is { } since)
                {
                    server = await factory.OpenAsync(owner, a.Id, ct);
                    if (server is null) { log.LogDebug("Coupons: the mailbox is not connected."); continue; }
                    var found = await server.SearchAsync(PromoQuery, PromoWindow, ct);
                    var seen = (await db.QueryAsync("select gmail_id from mail_coupon_seen where account_id = $1 and owner_id = $2", static r => r.GetString(0), ct, a.Id, owner)).ToHashSet(StringComparer.Ordinal);
                    foreach (var h in found.Where(h => h.Date >= since).OrderBy(h => h.Date))
                    {
                        var id = IdOf(h.GmailId, h.FolderId, h.Uid);
                        if (seen.Contains(id) || candidates.Any(c => c.GmailId == id)) continue;       // one mail in the label and in the tab counts once, by its Gmail id
                        candidates.Add(new Candidate(a.Id, h.FolderId, h.Uid, id, h.From, h.Subject, h.Date));
                    }
                }
                candidates = candidates.Take(MaxMails - reads.Count).ToList();
                if (candidates.Count == 0) continue;
                server ??= await factory.OpenAsync(owner, a.Id, ct);
                if (server is null) { log.LogDebug("Coupons: the mailbox is not connected."); continue; }
                foreach (var c in candidates)
                {
                    if (!taken.Add((c.Account, c.GmailId))) continue;
                    try
                    {
                        var body = await server.BodyAsync(c.Folder, (uint)c.Uid, false, ct);          // read-only: the mail stays unread (DECISIONS 8)
                        var text = MailAccess.PlainText(body).Text.Trim();
                        if (text.Length > CouponAnswer.MaxText) text = text[..CouponAnswer.MaxText];
                        if (text.Length == 0) { await MarkSeenAsync(owner, [c], ct); continue; }      // nothing to read in it
                        reads.Add(new Read(c, text));
                    }
                    catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogDebug("Coupons: a mail could not be read: {Cause}.", SyncFailure.Cause(e)); }
                }
            }
            catch (Exception e) when (!SyncFailure.IsStop(e, ct)) { log.LogWarning("The coupon sources of a mailbox could not be read: {Cause}.", SyncFailure.Cause(e)); }
            finally { if (server is not null) await server.DisposeAsync(); }
        }
        if (reads.Count == 0) return CouponResult.None;

        var asked = reads.Select((r, i) => new CouponMail(i + 1, SenderName.Of(r.C.From), r.C.Subject, DateOnly.FromDateTime(r.C.Date.UtcDateTime), r.Text)).ToList();
        var answer = await ai.AskAsync(owner, CouponAnswer.Prompt, CouponAnswer.Text(asked), MaxTokens, ct);
        if (!answer.Ok)
        {
            // ai_off and ai_limit never reached the hub: they do not use up Mail's own budget. Silent otherwise: only the code is logged. The mails are not marked: they are asked again later.
            log.LogDebug("Coupons: the AI gave {Code}.", answer.Error!.Code);
            var counted = answer.Error.Code is not (AiCodes.Off or AiCodes.Limit);
            if (counted) await RecordCallAsync(owner, ct);
            return CouponResult.None with { Calls = counted ? 1 : 0 };
        }
        await RecordCallAsync(owner, ct);

        var stored = 0;
        foreach (var f in CouponAnswer.Parse(answer.Value, asked))
        {
            var c = reads[f.Mail - 1].C;
            stored += await db.ExecAsync("""
                insert into mail_coupon (id, owner_id, account_id, gmail_id, folder_id, uid, subject, kind, shop, code, value, expires, balance, found)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
                on conflict do nothing
                """, ct, Ids.New(), owner, c.Account, c.GmailId, c.Folder, c.Uid, c.Subject.Length > CouponAnswer.MaxSubject ? c.Subject[..CouponAnswer.MaxSubject] : c.Subject, f.Kind, f.Shop, f.Code, f.Value, f.Expires, f.Balance, now);
        }
        await MarkSeenAsync(owner, reads.Select(r => r.C), ct);
        return new CouponResult(1, reads.Count, stored);
    }

    /// <summary>The id a mail is known by in the list: its Gmail id, else the folder and UID (a header of the cache may have no Gmail id).</summary>
    private static string IdOf(string gmailId, string folder, long uid) => gmailId.Length > 0 ? gmailId : folder + ":" + uid;

    private Task RecordCallAsync(Guid owner, CancellationToken ct) =>
        db.ExecAsync("insert into mail_coupon_call (owner_id, made) values ($1, $2)", ct, owner, clock.GetUtcNow());

    private async Task MarkSeenAsync(Guid owner, IEnumerable<Candidate> mails, CancellationToken ct)
    {
        foreach (var c in mails)
            await db.ExecAsync("insert into mail_coupon_seen (owner_id, account_id, gmail_id, seen_at) values ($1, $2, $3, $4) on conflict do nothing", ct, owner, c.Account, c.GmailId, clock.GetUtcNow());
    }
}
