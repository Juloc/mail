using Base.Core;
using Base.Data;
using Base.Service;
using Base.Ui;
using Base.Web.Files;
using Base.Web;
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
/// The text is kept on the server only sealed (<see cref="MailTexts"/>, DECISIONS 74); it stays in memory for a while (<see cref="MailMemory"/>, <see cref="HtmlStore"/>). With <c>MarkRead</c> the unread mails shown are marked read: the copy at once, the server after the page is
/// answered (<see cref="ReadMarks"/>). The reading page does not wait for Gmail (DECISIONS 70): it shows what memory and Mail's copy hold, and the rest takes its place by itself. When Gmail is slow or away, the page shows that with a way to try again; only a mail the copy does not hold is then an error, never an empty mail.
/// </summary>
[NoTool("the person's own reading page; the AI reads through its own tools, which never mark a mail as read (DECISIONS 8, 31)")]
public sealed class ReadConversation(NpgsqlDataSource db, IServiceProvider services, HtmlStore frames, Mail.Inbox.SearchStore searches, ReadLimits limits, LiveHub live, ILogger<ReadConversation> log, TimeProvider clock)
    : Service<ConversationQuery, Conversation>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    private static readonly TimeSpan FirstLook = TimeSpan.FromMilliseconds(150);

    public static Error NotThere => Error.NotFound("mail.not_found", "The mail was not found.");

    protected override async ValueTask<Result<Conversation>> Run(Call<ConversationQuery> c)
    {
        var q = c.In;
        // another person's account is never "gone": it was never there for this one
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return MailAccess.AccountNotFound;
        if (!ConversationQuery.IsId(q.Id)) return NotThere;
        if (services.GetService<MailReader>() is not { } reader || services.GetService<IMailServerFactory>() is null) return MailAccess.NotConnected;

        var watch = Stopwatch.StartNew();
        // what is kept on the server stands in memory before anything is asked
        var stored = services.GetService<MailTexts>() is { } texts && services.GetService<MailMemory>() is { } hand
            ? await texts.FillAsync(hand, c.UserId, q.Account, Picked.From(cached.Copies, q.Id, q.All).Refs.Select(r => r.GmailId), c.Ct) : 0;
        // every text the copy knows of is at hand, only "which mails has this conversation" is not: answer with these, the question runs beside
        if (q.Quick && services.GetService<MailMemory>() is { } memory && cached.Copies.FirstOrDefault(x => x.GmailId == q.Id) is { ThreadId: { Length: > 0 } thread }
            && memory.Thread(c.UserId, q.Account, thread) is null && Picked.From(cached.Copies, q.Id, q.All).Refs.All(r => memory.Get(c.UserId, q.Account, r.GmailId) is not null))
        {
            var (beside, _) = reader.Join(c.UserId, q, cached);
            if (!beside.IsCompleted)
            {
                Tell(beside, c.UserId);
                var held = await HeldAsync(c, cached, slow: false);
                log.LogInformation("Opened a mail in {Milliseconds} ms with {Questions} questions to the mailbox, {From}.", watch.ElapsedMilliseconds, 0, stored > 0 ? "from the store" : "from memory");
                return held!;
            }
        }

        ThreadRead? read;
        var (reading, age) = reader.Join(c.UserId, q, cached);
        var left = limits.Read > age ? limits.Read - age : TimeSpan.Zero;
        // the page waits only a moment: then it shows what is at hand, and the texts take their place by themselves. After the whole wait it says that the mailbox is slow
        if (q.Quick && left > TimeSpan.Zero && cached.Copies.Any(x => x.GmailId == q.Id))
        {
            await Task.WhenAny(reading, Task.Delay(left < FirstLook ? left : FirstLook, c.Ct));
            c.Ct.ThrowIfCancellationRequested();
            if (!reading.IsCompleted)
            {
                Tell(reading, c.UserId);
                var held = await HeldAsync(c, cached, slow: false);
                log.LogInformation("Opened a mail in {Milliseconds} ms with {Questions} questions to the mailbox, {From}.", watch.ElapsedMilliseconds, 0, held!.Coming ? "from the copy first" : "from memory");
                return held;
            }
        }
        try { read = await reading.WaitAsync(left, c.Ct); }
        catch (TimeoutException) when (!reading.IsCompleted)
        {
            // still being read: the page says so, and the text takes the sentence's place by itself
            Tell(reading, c.UserId);
            return await HeldAsync(c, cached, slow: true, pending: true) ?? (Result<Conversation>)MailAccess.Slow;
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested)
        {
            reader.Told(c.UserId, q);
            return await HeldAsync(c, cached, slow: true) ?? (Result<Conversation>)MailAccess.Slow;
        }
        catch (MailServerException e)
        {
            reader.Told(c.UserId, q);
            var held = await HeldAsync(c, cached, slow: true);
            // every text is here: nothing is wrong to say, at most a picture stays empty
            if (held is { Slow: false }) return held;
            if (e.Code is not ("mail.unreachable" or "mail.imap_protocol" or "mail.failed" or "mail.imap_command")) return Failed(e);
            return held ?? (Result<Conversation>)Failed(e);
        }
        if (read is null) return NotThere;
        var (picked, mails, sent) = (read.Picked, read.Mails, read.Sent);
        if (mails.FirstOrDefault(m => m.Header.GmailId == q.Id) is not { } opened) return NotThere;

        var shown = await ShowAsync(c, cached, mails, sent);
        var conversation = new Conversation(opened.Header.Subject, cached.AccountName, cached.Address, picked.Folders, shown, picked.Older,
            mails.Any(m => m.Header.Starred), picked.InInbox, picked.InTrash);

        // last: a fault anywhere before leaves every mail unread
        if (q.MarkRead) await MarkReadAsync(q, c.UserId, mails, cached.Copies, c.Ct);
        log.LogInformation("Opened a mail in {Milliseconds} ms with {Questions} questions to the mailbox, {From}.", watch.ElapsedMilliseconds, read.Questions, read.Questions > 0 ? "from the mailbox" : stored > 0 ? "from the store" : "from memory");
        return conversation;
    }

    // what was read, or that it failed, is told to the open page, which asks again
    private void Tell(Task reading, Guid owner) => _ = reading.ContinueWith(_ =>
    {
        live.PublishRegion(Mail.Sync.SyncRound.Topic(owner), ConversationRegion.Top);
        live.PublishRegion(Mail.Sync.SyncRound.Topic(owner), ConversationRegion.Rest);
    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    // the mails as the page shows them, the newest first; a link that names another domain is no reason to warn when the confirmed sender has written for a while (DECISIONS 69)
    private async Task<List<ShownMail>> ShowAsync(Call<ConversationQuery> c, CachedConversation cached, IReadOnlyList<ThreadMail> mails, HashSet<string> sent)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var shown = Show(c, cached, mails, sent, links);
        if (links.Count == 0) return shown;
        // at another server nobody confirms a sender, so a known address says nothing there
        var known = cached.Other ? [] : await KnownSenders.OfAsync(db, c.UserId, links.Values, [.. links.Keys], c.Ct);
        return [.. shown.Select(m => !links.TryGetValue(m.Id, out var sender) ? m : known.Contains(sender) ? m with { Suspicious = false } : m with { Code = null })];
    }

    private List<ShownMail> Show(Call<ConversationQuery> c, CachedConversation cached, IReadOnlyList<ThreadMail> mails, HashSet<string> sent, Dictionary<string, string> links)
    {
        var q = c.In;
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
                why = outside ? SuspiciousMail.Reason(m.Header.From, m.Authentication, m.Html, m.Spam || cached.Copies.Any(x => x.GmailId == m.Header.GmailId && x.Role == "junk"), own, ct, gmail: !cached.Other) : null;
                suspicious = why is not null;
            }))
                (outside, suspicious, why) = (m.Html!.Contains("//", StringComparison.Ordinal), true, "time");
            // a fixed word only: never an address, a subject or an id
            var held = outside && SuspiciousMail.HoldsPictures(why);
            if (held) log.LogInformation("Pictures of a mail are held back: {Reason}.", why);
            else if (why == "link") links[m.Header.GmailId] = Mail.Compose.ComposeChecks.AddressOf(m.Header.From).ToLowerInvariant();
            else if (suspicious) log.LogInformation("A mail carries a warning: {Reason}.", why);
            // the code of a mail of the last day, never of one that looks suspicious (a link alone is judged by the sender, in ShowAsync)
            var code = own ? null : SignInCode.Of(m.Header.Subject, text, Arrival(m), clock.GetUtcNow());
            if (code is not null && (suspicious && why != "link" || !framed && SuspiciousMail.Reason(m.Header.From, m.Authentication, null, m.Spam || cached.Copies.Any(x => x.GmailId == m.Header.GmailId && x.Role == "junk"), own, c.Ct, gmail: !cached.Other) is not null))
                code = null;
            shown.Add(new ShownMail(m.Header.GmailId, m.Header.From, own, m.To, m.Cc, ShownDate(m), text, framed, cut, m.TooBig, m.Files, outside, framed ? LockedHtml.SizeOf(m.Html) : LockedSize.Long, suspicious, held, code, m.Partial));
        }
        shown.Reverse();
        return shown;
    }

    // what is at hand without asking the mailbox: the texts memory and the store hold, else the heads and first words of Mail's copy. Null when neither holds the opened mail
    private async Task<Conversation?> HeldAsync(Call<ConversationQuery> c, CachedConversation cached, bool slow, bool pending = false)
    {
        var q = c.In;
        if (cached.Copies.FirstOrDefault(x => x.GmailId == q.Id) is not { } known) return null;
        var memory = services.GetService<MailMemory>();
        var copies = memory?.Thread(c.UserId, q.Account, known.ThreadId) is { } members ? MailReader.Merge(cached.Copies, members, known.ThreadId) : cached.Copies;
        var picked = Picked.From(copies, q.Id, q.All);
        var kept = picked.Refs.Select(r => memory?.Get(c.UserId, q.Account, r.GmailId)).OfType<ThreadMail>().Select(m => MailReader.WithState(m, copies)).ToList();
        var missing = picked.Refs.Select(r => r.GmailId).Except(kept.Select(m => m.Header.GmailId), StringComparer.Ordinal).ToArray();
        // kept without all of its pictures: its text shows at once, and it counts as missing until the mailbox has given it whole
        var stored = services.GetService<MailTexts>() is { } texts ? (await texts.GetAsync(c.UserId, q.Account, missing, c.Ct)).Select(m => MailReader.WithState(m, copies)).ToList() : [];
        var without = missing.Except(stored.Select(m => m.Header.GmailId), StringComparer.Ordinal).ToArray();
        kept.AddRange(stored);
        var heads = without.Length == 0 ? [] : await db.QueryAsync("""
            select distinct on (gmail_id) gmail_id, from_text, subject, date, snippet, starred from mail_header
            where owner_id = $1 and account_id = $2 and gmail_id = any($3) order by gmail_id
            """, static r => (Id: r.GetString(0), From: r.GetString(1), Subject: r.GetString(2), Date: r.GetFieldValue<DateTimeOffset>(3), Snippet: r.GetString(4), Starred: r.GetBoolean(5)),
            c.Ct, c.UserId, q.Account, without);
        var sent = CachedMail.SentOf(copies);
        var full = await ShowAsync(c, cached, kept, sent);
        var shown = picked.Refs.Select(r => full.FirstOrDefault(m => m.Id == r.GmailId)
                ?? (heads.FirstOrDefault(h => h.Id == r.GmailId) is { Id: not null } h ? new ShownMail(h.Id, h.From, sent.Contains(h.Id), [], [], h.Date, h.Snippet, false, false, false, []) : null))
            .OfType<ShownMail>().ToList();
        var subject = kept.FirstOrDefault(m => m.Header.GmailId == q.Id)?.Header.Subject ?? heads.FirstOrDefault(h => h.Id == q.Id).Subject;
        if (subject is null) return null;
        // only what is shown with its text
        if (q.MarkRead) await MarkReadAsync(q, c.UserId, kept, copies, c.Ct);
        return new Conversation(subject, cached.AccountName, cached.Address, picked.Folders, shown, picked.Older, kept.Any(m => m.Header.Starred) || heads.Any(h => h.Starred), picked.InInbox, picked.InTrash,
            Slow: slow && without.Length > 0, More: !slow, Coming: !slow && missing.Length > 0, Pending: pending && missing.Length > 0);
    }

    private static DateTimeOffset Arrival(ThreadMail m) => m.Arrived ?? m.Header.Date;

    /// <summary>The date the sender wrote when it is within a day of the arrival, else the arrival.</summary>
    private static DateTimeOffset ShownDate(ThreadMail m) => (m.Header.Date - Arrival(m)).Duration() <= TimeSpan.FromDays(1) ? m.Header.Date : Arrival(m);

    /// <summary>A mail server's fault as the error of a page: its stable code, never its words.</summary>
    internal static Error Failed(MailServerException e) => e.Code == "mail.not_connected" ? MailAccess.NotConnected : new Error(ErrorKind.BadGateway, e.Code, "The mailbox did not answer.");

    // the copy says read at once; the server is told after the page is answered
    private async Task MarkReadAsync(ConversationQuery q, Guid owner, IReadOnlyList<ThreadMail> shown, IReadOnlyList<MailCopy> copies, CancellationToken ct)
    {
        if (services.GetService<ReadMarks>() is not { } marks) return;
        var account = q.Account;
        var unread = shown.Where(m => !m.Header.Seen).ToList();
        if (q.Opening is { } opening)
        {
            var first = marks.Once(owner, opening, q.Quick, copies.Where(x => x.Seen).Select(x => x.GmailId), shown.Select(m => m.Header.GmailId));
            unread.RemoveAll(m => !first.Contains(m.Header.GmailId));
        }
        if (unread.Count == 0) return;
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
