using Base.Core;
using Base.Data;
using Base.Service;
using Base.Ui;
using Base.Web.Files;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using System.Diagnostics;

namespace Mail.Reading;

/// <summary>
/// The conversation of one mail for the reading page: found by the mail's lasting id in the person's own account (else "not found"), read by <see cref="MailReader"/> from memory and a ready connection, without its attachments, the newest mail first.
/// Nothing of the text is stored (DECISIONS 5); it stays in memory for a while (<see cref="MailMemory"/>, <see cref="HtmlStore"/>). With <c>MarkRead</c> the unread mails shown are marked read: the copy at once, the server after the page is
/// answered (<see cref="ReadMarks"/>). When Gmail is slow or away, the page shows what Mail's copy holds (head and first words) with a way to try again; only a mail the copy does not hold is then an error, never an empty mail.
/// </summary>
[NoTool("the person's own reading page; the AI reads through its own tools, which never mark a mail as read (DECISIONS 8, 31)")]
public sealed class ReadConversation(NpgsqlDataSource db, IServiceProvider services, HtmlStore frames, Mail.Inbox.SearchStore searches, ReadLimits limits, ILogger<ReadConversation> log)
    : Service<ConversationQuery, Conversation>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    public static Error NotThere => Error.NotFound("mail.not_found", "The mail was not found.");

    protected override async ValueTask<Result<Conversation>> Run(Call<ConversationQuery> c)
    {
        var q = c.In;
        // another person's account is never "gone": it was never there for this one
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return MailAccess.AccountNotFound;
        if (!ConversationQuery.IsId(q.Id)) return NotThere;
        if (services.GetService<MailReader>() is not { } reader || services.GetService<IMailServerFactory>() is null) return MailAccess.NotConnected;

        var watch = Stopwatch.StartNew();
        ThreadRead? read;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
            limit.CancelAfter(limits.Read);
            read = await reader.StartAsync(c.UserId, q, cached).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { return await FromCopyAsync(c, cached) ?? (Result<Conversation>)MailAccess.Slow; }
        catch (MailServerException e) when (e.Code is "mail.unreachable" or "mail.imap_protocol" or "mail.failed" or "mail.imap_command") { return await FromCopyAsync(c, cached) ?? (Result<Conversation>)Failed(e); }
        catch (MailServerException e) { return Failed(e); }
        if (read is null) return NotThere;
        var (picked, mails, sent) = (read.Picked, read.Mails, read.Sent);
        if (mails.FirstOrDefault(m => m.Header.GmailId == q.Id) is not { } opened) return NotThere;

        var shown = new List<ShownMail>(mails.Count);
        var looking = new LookBudget(SuspiciousMail.Budget);          // for the whole conversation
        foreach (var m in mails.OrderBy(Arrival).ThenBy(m => m.Header.GmailId, StringComparer.Ordinal))       // oldest first into the store, so the newest mails stay when it is full
        {
            var framed = MailShape.NeedsFrame(m.Text, m.Html);
            if (framed) frames.Put(c.UserId, q.Account, m.Header.GmailId, MailShape.Marked(m.Html!, m.Pictures));
            var (text, cut) = MailShape.TextOf(m);
            var own = m.Sent || sent.Contains(m.Header.GmailId);
            var outside = false;
            var suspicious = false;
            string? why = null;
            // used up: suspicious, and nothing is fetched by itself
            if (framed && !looking.Run(ct =>
            {
                outside = MailShape.HasOutsidePictures(m.Html!, ct);
                why = outside ? SuspiciousMail.Reason(m.Header.From, m.Authentication, m.Html, m.Spam || cached.Copies.Any(x => x.GmailId == m.Header.GmailId && x.Role == "junk"), own, ct) : null;
                suspicious = why is not null;
            }))
                (outside, suspicious, why) = (m.Html!.Contains("//", StringComparison.Ordinal), true, "time");
            // a fixed word only: never an address, a subject or an id
            if (outside && why is not null) log.LogInformation("Pictures of a mail are held back: {Reason}.", why == "sender" && cached.Other ? "unconfirmed" : why);
            shown.Add(new ShownMail(m.Header.GmailId, m.Header.From, own, m.To, m.Cc, ShownDate(m), text, framed, cut, m.TooBig, m.Files, outside, framed ? LockedHtml.SizeOf(m.Html) : LockedSize.Long, suspicious));
        }
        shown.Reverse();
        var conversation = new Conversation(opened.Header.Subject, cached.AccountName, cached.Address, picked.Folders, shown, picked.Older,
            mails.Any(m => m.Header.Starred), picked.InInbox, picked.InTrash, Unconfirmed: cached.Other);

        // last: a fault anywhere before leaves every mail unread
        if (q.MarkRead) await MarkReadAsync(c.UserId, q.Account, [.. mails.Where(m => !m.Header.Seen)], cached.Copies, c.Ct);
        log.LogInformation("Opened a mail in {Milliseconds} ms with {Questions} questions to the mailbox.", watch.ElapsedMilliseconds, read.Questions);
        return conversation;
    }

    // the heads and first words Mail's copy holds, when the mailbox does not answer in time; null when it does not hold the mail
    private async Task<Result<Conversation>?> FromCopyAsync(Call<ConversationQuery> c, CachedConversation cached)
    {
        var q = c.In;
        if (cached.Copies.All(x => x.GmailId != q.Id)) return null;
        var picked = Picked.From(cached.Copies, q.Id, q.All);
        var heads = await db.QueryAsync("""
            select distinct on (gmail_id) gmail_id, from_text, subject, date, snippet, starred from mail_header
            where owner_id = $1 and account_id = $2 and gmail_id = any($3) order by gmail_id
            """, static r => (Id: r.GetString(0), From: r.GetString(1), Subject: r.GetString(2), Date: r.GetFieldValue<DateTimeOffset>(3), Snippet: r.GetString(4), Starred: r.GetBoolean(5)),
            c.Ct, c.UserId, q.Account, picked.Refs.Select(r => r.GmailId).ToArray());
        var sent = CachedMail.SentOf(cached.Copies);
        var shown = picked.Refs.Select(r => heads.FirstOrDefault(h => h.Id == r.GmailId)).Where(h => h.Id is not null)
            .Select(h => new ShownMail(h.Id, h.From, sent.Contains(h.Id), [], [], h.Date, h.Snippet, false, false, false, [])).ToList();
        if (heads.FirstOrDefault(h => h.Id == q.Id) is not { Id: not null } opened) return null;
        return new Conversation(opened.Subject, cached.AccountName, cached.Address, picked.Folders, shown, picked.Older, heads.Any(h => h.Starred), picked.InInbox, picked.InTrash, Slow: true);
    }

    private static DateTimeOffset Arrival(ThreadMail m) => m.Arrived ?? m.Header.Date;

    /// <summary>The date the sender wrote when it is within a day of the arrival, else the arrival.</summary>
    private static DateTimeOffset ShownDate(ThreadMail m) => (m.Header.Date - Arrival(m)).Duration() <= TimeSpan.FromDays(1) ? m.Header.Date : Arrival(m);

    /// <summary>A mail server's fault as the error of a page: its stable code, never its words.</summary>
    internal static Error Failed(MailServerException e) => e.Code == "mail.not_connected" ? MailAccess.NotConnected : new Error(ErrorKind.BadGateway, e.Code, "The mailbox did not answer.");

    // the copy says read at once; the server is told after the page is answered
    private async Task MarkReadAsync(Guid owner, Guid account, IReadOnlyList<ThreadMail> unread, IReadOnlyList<MailCopy> copies, CancellationToken ct)
    {
        if (unread.Count == 0 || services.GetService<ReadMarks>() is not { } marks) return;
        var ids = unread.Select(m => m.Header.GmailId).ToArray();
        try
        {
            await db.ExecAsync(Organizer.SeenSql, ct, owner, account, ids, true);
            searches.MarkSeen(owner, account, ids);
            services.GetService<MailMemory>()?.MarkSeen(owner, account, ids, true);
            marks.Add(owner, account, [.. unread.Select(m => (m.Header.FolderId, m.Header.GmailId))], [.. copies.Where(x => ids.Contains(x.GmailId)).Select(x => x.FolderId)]);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("Marking mail of account {Account} as read failed: {Code}", account, e.GetType().Name); }
    }
}
