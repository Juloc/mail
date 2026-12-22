using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// The conversation of one mail for the reading page: found by the mail's lasting id in the person's own account (else "not found"), read from the mailbox over ONE connection without its attachments, the newest mail first.
/// Nothing of the text is stored (DECISIONS 5); the HTML of a mail that goes into the frame stays in memory for a few minutes (<see cref="HtmlStore"/>). With <c>MarkRead</c> the unread mails shown are marked read, once the page's data is complete, on the
/// server and in the copy, asked for by their ids right before (DECISIONS 36); when that fails the page is shown all the same. A mailbox that does not answer is an error, never an empty mail.
/// </summary>
[NoTool("the person's own reading page; the AI reads through its own tools, which never mark a mail as read (DECISIONS 8, 31)")]
public sealed class ReadConversation(NpgsqlDataSource db, IServiceProvider services, HtmlStore frames, ReadLimits limits, ILogger<ReadConversation> log)
    : Service<ConversationQuery, Conversation>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    public static Error NotThere => Error.NotFound("mail.not_found", "The mail was not found.");

    // $1 owner, $2 account, $3 the ids marked: the copy's flags, and the unread numbers of their folders
    private const string MarkSql = """
        with changed as (update mail_header set seen = true where owner_id = $1 and account_id = $2 and gmail_id = any($3) and not seen returning folder_id)
        update mail_sync s set unread = greatest(s.unread - c.n, 0) from (select folder_id, count(*)::int as n from changed group by folder_id) c
        where s.owner_id = $1 and s.account_id = $2 and s.folder_id = c.folder_id
        """;

    protected override async ValueTask<Result<Conversation>> Run(Call<ConversationQuery> c)
    {
        var q = c.In;
        if (!ConversationQuery.IsId(q.Id)) return NotThere;
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return NotThere;       // not this person's account
        if (services.GetService<IMailServerFactory>() is not { } factory) return MailAccess.NotConnected;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
        limit.CancelAfter(limits.Read);
        try
        {
            await using var server = await factory.OpenAsync(c.UserId, q.Account, limit.Token);
            if (server is null) return NotThere;

            Picked picked;
            List<ThreadMail> mails;
            var sent = CachedMail.SentOf(cached.Copies);
            if (cached.Copies.FirstOrDefault(x => x.GmailId == q.Id) is { } known)
            {
                picked = Picked.From(await WholeAsync(server, cached.Copies, known.ThreadId, limit.Token), q.Id, q.All);
                mails = [.. await server.ReadThreadAsync(picked.Refs, limit.Token)];
            }
            else
            {
                // a mail the copy does not hold (an old search hit): read it from all mail first, then what the copy knows of its conversation
                picked = Picked.From(cached.Copies, q.Id, q.All);
                mails = [.. await server.ReadThreadAsync([new ThreadRef("", 0, q.Id)], limit.Token)];
                if (mails.Count > 0 && mails[0].Header.ThreadId.Length > 0)
                {
                    var copies = await WholeAsync(server, await CachedMail.ThreadAsync(db, c.UserId, q.Account, mails[0].Header.ThreadId, c.Ct), mails[0].Header.ThreadId, limit.Token);
                    sent.UnionWith(CachedMail.SentOf(copies));
                    if (copies.Count > 0)
                    {
                        picked = Picked.From([.. copies.Where(x => x.FolderId.Length > 0 || x.GmailId != q.Id), new MailCopy("", 0, q.Id, mails[0].Header.ThreadId, Arrival(mails[0]), "", "")], q.Id, q.All);
                        mails.AddRange(await server.ReadThreadAsync([.. picked.Refs.Where(r => r.GmailId != q.Id)], limit.Token));
                    }
                }
            }
            if (mails.FirstOrDefault(m => m.Header.GmailId == q.Id) is not { } opened) return NotThere;

            var shown = new List<ShownMail>(mails.Count);
            foreach (var m in mails.OrderBy(Arrival).ThenBy(m => m.Header.GmailId, StringComparer.Ordinal))       // oldest first into the store, so the newest mails stay when it is full
            {
                var framed = MailShape.NeedsFrame(m.Text, m.Html);
                if (framed) frames.Put(c.UserId, q.Account, m.Header.GmailId, MailShape.WithPictures(m.Html!, m.Pictures));
                var (text, cut) = MailShape.TextOf(m);
                shown.Add(new ShownMail(m.Header.GmailId, m.Header.From, m.Sent || sent.Contains(m.Header.GmailId), m.To, m.Cc, ShownDate(m), text, framed, cut, m.TooBig, m.Files, framed && MailShape.HasOutsidePictures(m.Html!)));
            }
            shown.Reverse();
            var conversation = new Conversation(opened.Header.Subject, cached.AccountName, cached.Address, picked.Folders, shown, picked.Older);

            // last: a fault anywhere before leaves every mail unread
            if (q.MarkRead) await MarkReadAsync(server, c.UserId, q.Account, [.. mails.Where(m => !m.Header.Seen)], c.Ct);
            return conversation;
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { return MailAccess.Slow; }
        catch (MailServerException e) { return Failed(e); }
    }

    /// <summary>
    /// What the copy knows of the conversation plus the mails only "all mail" holds (archived, without a label: the sync does not copy that folder), each with the time the server took it in: order, "newest" and the ten
    /// newest go by that, because the copy's date is the Date line a sender writes as they like. The server's answer is a help: without it the page shows what the copy knows.
    /// </summary>
    private static async Task<IReadOnlyList<MailCopy>> WholeAsync(IMailServer server, IReadOnlyList<MailCopy> copies, string threadId, CancellationToken ct)
    {
        if (threadId.Length == 0) return copies;
        var arrived = (await server.ThreadMembersAsync(threadId, ct)).DistinctBy(m => m.GmailId).ToDictionary(m => m.GmailId, m => m.Date, StringComparer.Ordinal);
        var known = copies.Select(x => x.GmailId).ToHashSet(StringComparer.Ordinal);
        return [.. copies.Select(x => arrived.TryGetValue(x.GmailId, out var at) ? x with { Date = at } : x),
            .. arrived.Where(m => !known.Contains(m.Key)).Select(m => new MailCopy("", 0, m.Key, threadId, m.Value, "", ""))];
    }

    private static DateTimeOffset Arrival(ThreadMail m) => m.Arrived ?? m.Header.Date;

    /// <summary>The date the sender wrote when it is within a day of the arrival, else the arrival.</summary>
    private static DateTimeOffset ShownDate(ThreadMail m) => (m.Header.Date - Arrival(m)).Duration() <= TimeSpan.FromDays(1) ? m.Header.Date : Arrival(m);

    /// <summary>A mail server's fault as the error of a page: its stable code, never its words.</summary>
    internal static Error Failed(MailServerException e) => e.Code == "mail.not_connected" ? MailAccess.NotConnected : new Error(ErrorKind.BadGateway, e.Code, "The mailbox did not answer.");

    private async Task MarkReadAsync(IMailServer server, Guid owner, Guid account, IReadOnlyList<ThreadMail> unread, CancellationToken ct)
    {
        if (unread.Count == 0) return;
        var marked = new List<string>();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(limits.Mark);
            foreach (var folder in unread.GroupBy(m => m.Header.FolderId))
            {
                // the number is asked again by the id right before the change: never a remembered UID alone
                var now = await server.FindAsync(folder.Key, [.. folder.Select(m => m.Header.GmailId)], limit.Token);
                if (now.Count == 0) continue;
                await server.SetFlagsAsync(folder.Key, [.. now.Values], true, null, limit.Token);
                marked.AddRange(now.Keys);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { Note(account, e); }
        if (marked.Count == 0) return;
        try { await db.ExecAsync(MarkSql, ct, owner, account, marked.ToArray()); }
        catch (Exception e) when (!ct.IsCancellationRequested) { Note(account, e); }
    }

    // the mails are read and shown; only the mark is missing, and the next visit or the sync puts it right. Codes only in the log
    private void Note(Guid account, Exception e) =>
        log.LogWarning("Marking mail of account {Account} as read failed: {Code}", account, e is MailServerException m ? m.Code : e.GetType().Name);
}
