using System.Globalization;
using Base.Core;
using Base.Service;

namespace Mail.Tools;

// S5: one compact picture for the AI's morning overview (DECISIONS 29). It answers only from Mail's own copy (the sync updates it every minute): the mailbox is never opened, no body is read.

/// <summary>One new inbox mail as the digest lists it: enough to call read_mail on it (folder + uid + account) or to act on it (<paramref name="Id"/>), no text beyond the short snippet.</summary>
public sealed record DigestMail(string Folder, uint Uid, string Id, string From, string Subject, string Snippet, DateTimeOffset Date, bool Seen, bool Starred);

/// <param name="NewCount">Inbox mails with a date at or after "since".</param>
/// <param name="Unread">Unread mails of the inbox, all dates.</param>
/// <param name="Newest">Up to 15 of the new mails, newest first.</param>
/// <param name="LastSynced">When the sync last finished a folder of this account; null before the first sync.</param>
/// <param name="Cleanup">The tidy level the person chose: auto, review or off.</param>
/// <param name="TidyOpen">Moves the AI proposed that the person has not decided yet.</param>
public sealed record DigestMailbox(string Account, string Name, int NewCount, int Unread, IReadOnlyList<DigestMail> Newest, DateTimeOffset? LastSynced, string Cleanup, int TidyOpen);

/// <summary>An open coupon that runs out soon. The code itself is never part of the digest: <paramref name="HasCode"/> only says there is one.</summary>
public sealed record DigestCoupon(string Shop, string Value, DateOnly Expires, bool HasCode);

/// <param name="Since">The moment the digest counts from (after the 7 day limit was applied).</param>
public sealed record DigestAnswer(DateTimeOffset Since, IReadOnlyList<DigestMailbox> Mailboxes, IReadOnlyList<DigestCoupon> CouponsSoon);

/// <param name="Since">An ISO time, for example 2026-12-19T06:00:00Z. 24 hours ago when left out; never more than 7 days back (an older time is cut to 7 days).</param>
public sealed record DigestInput(string? Since = null)
{
    public const int MaxDays = 7, MaxMails = 15, SnippetLength = 160, CouponDays = 7;
}

/// <summary>The morning overview from Mail's own copy: per mailbox what is new, what is unread, the cleanup level and the open proposals, and once the coupons that run out within 7 days. No Gmail call (DECISIONS 29).</summary>
[Tool(Main = true)]
public sealed class Digest(IServiceProvider services) : Service<DigestInput, DigestAnswer>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    private static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return string.IsNullOrWhiteSpace(text) || DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out time);
    }

    protected override Error? Validate(DigestInput input)
    {
        var v = new Validator();
        v.OptionalText("since", input.Since, 40);
        if (!TryTime(input.Since, out _)) v.Fail("since", "invalid");
        return v.Error;
    }

    // All $1 owner. The new mails and their count of the inbox role per account ($2 since); the newest 15 per account only travel, the count covers all of them.
    private static readonly string NewSql = $"""
        select account_id, folder_id, uid, from_text, from_snippet, subject, date, seen, starred, total, gmail_id from (
          select h.account_id, h.folder_id, h.uid, h.gmail_id, h.from_text, left(h.snippet, {DigestInput.SnippetLength}) as from_snippet, h.subject, h.date, h.seen, h.starred, coalesce(h.arrived, h.date) as at,
                 count(*) over (partition by h.account_id) as total,
                 row_number() over (partition by h.account_id order by coalesce(h.arrived, h.date) desc, h.uid desc) as n
          from mail_header h join mail_sync s on s.owner_id = h.owner_id and s.account_id = h.account_id and s.folder_id = h.folder_id and s.role = 'inbox'
          where h.owner_id = $1 and coalesce(h.arrived, h.date) >= $2) x
        where n <= {DigestInput.MaxMails} order by account_id, at desc, uid desc
        """;

    private const string SyncSql = "select account_id, coalesce(sum(unread) filter (where role = 'inbox'), 0)::int, max(synced_at) from mail_sync where owner_id = $1 group by account_id";

    private const string TidySql = "select account_id, count(*)::int from mail_tidy where owner_id = $1 and state = 'proposed' group by account_id";

    // $2 today, $3 the last day
    private const string CouponSql = "select shop, value, expires, code <> '' from mail_coupon where owner_id = $1 and kind = 'coupon' and state = 'open' and expires between $2 and $3 order by expires, shop, id";

    protected override async ValueTask<Result<DigestAnswer>> Run(Call<DigestInput> c)
    {
        var accounts = await MailAccess.AccountsAsync(services, c.UserId, null, c.Ct);
        if (!accounts.Ok) return accounts.Error!;
        var now = DateTimeOffset.UtcNow;
        TryTime(c.In.Since, out var asked);
        var since = string.IsNullOrWhiteSpace(c.In.Since) ? now.AddHours(-24) : asked;
        var oldest = now.AddDays(-DigestInput.MaxDays);
        if (since < oldest) since = oldest;                    // clamped, not refused: a morning overview of "the last month" is still a useful answer
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var batch = c.Sql.Batch();
        var fresh = batch.Add(NewSql, static r => (Account: r.GetGuid(0), Mail: new DigestMail(r.GetString(1), (uint)r.GetInt64(2), r.GetString(10), r.GetString(3), r.GetString(5), r.GetString(4), r.GetFieldValue<DateTimeOffset>(6), r.GetBoolean(7), r.GetBoolean(8)), Total: (int)r.GetInt64(9)), c.UserId, since);
        var sync = batch.Add(SyncSql, static r => (Account: r.GetGuid(0), Unread: r.GetInt32(1), Synced: r.IsDBNull(2) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(2)), c.UserId);
        var tidy = batch.Add(TidySql, static r => (Account: r.GetGuid(0), Count: r.GetInt32(1)), c.UserId);
        var coupons = batch.Add(CouponSql, static r => new DigestCoupon(r.GetString(0), r.GetString(1), DateOnly.FromDateTime(r.GetFieldValue<DateTime>(2)), r.GetBoolean(3)), c.UserId, today, today.AddDays(DigestInput.CouponDays));
        await batch.RunAsync(c.Ct);
        var boxes = accounts.Value.Select(a =>
        {
            var mails = fresh.Items.Where(x => x.Account == a.Id).ToList();
            var s = sync.Items.FirstOrDefault(x => x.Account == a.Id);
            return new DigestMailbox(a.Address, a.Name, mails.Count == 0 ? 0 : mails[0].Total, s.Unread, [.. mails.Select(x => x.Mail)], s.Synced, a.Cleanup, tidy.Items.FirstOrDefault(x => x.Account == a.Id).Count);
        }).ToList();
        return new DigestAnswer(since, boxes, coupons.Items);
    }
}
