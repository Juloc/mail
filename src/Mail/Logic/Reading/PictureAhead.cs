using Base.Data;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// Fetches the pictures of the new mails that wait (decision 62), at most <see cref="AtOnce"/> mails at once and <see cref="Tries"/> times each. A mail is read on the ready connection the reading uses, checked like a
/// page checks it (<see cref="SuspiciousMail"/>: sender confirmed, nothing that looks like fraud, not spam) BEFORE any address is asked, and only its picture addresses are used: nothing of its text is kept.
/// A sent mail, a mail that has left the inbox, or one in the trash or spam is never fetched.
/// </summary>
public sealed class PictureAhead(NpgsqlDataSource db, IServiceProvider services, KeptPictures kept, TimeProvider clock, ILogger<PictureAhead> log)
{
    public const int AtOnce = 2, Tries = 2, PerRun = 50;

    /// <summary>For reading the mail and, once more, for fetching its pictures.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private sealed record Job(Guid Owner, Guid Account, string Id);

    private static TimeSpan Delay() => TimeSpan.FromSeconds(Random.Shared.Next(60, 601));

    /// <summary>Takes the jobs that are due.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // a second try that was cut off by a restart is not made a third time
        await db.ExecAsync("delete from mail_picture_job where tries >= $1 and due_at <= $2", ct, Tries, now);
        var due = await db.QueryAsync("select owner_id, account_id, gmail_id from mail_picture_job where due_at <= $1 order by due_at limit $2",
            static r => new Job(r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, now, PerRun);
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (job, token) => await RunAsync(job, token));
    }

    private async Task RunAsync(Job job, CancellationToken ct)
    {
        // counted before it is made, so a stop in the middle counts too
        var tries = await db.QueryAsync("update mail_picture_job set tries = tries + 1, due_at = $4 where owner_id = $1 and account_id = $2 and gmail_id = $3 returning tries",
            static r => r.GetInt32(0), ct, job.Owner, job.Account, job.Id, clock.GetUtcNow() + Delay());
        if (tries.Count == 0) return;
        var done = tries[0] >= Tries;
        try { done |= await FetchAsync(job, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("The pictures of a new mail of account {Account} were not fetched: {Error}.", job.Account, e.GetType().Name); }
        if (done) await db.ExecAsync("delete from mail_picture_job where owner_id = $1 and account_id = $2 and gmail_id = $3", ct, job.Owner, job.Account, job.Id);
    }

    /// <summary>True when there is nothing more to do for this mail.</summary>
    private async Task<bool> FetchAsync(Job job, CancellationToken ct)
    {
        if (!kept.Room() || services.GetService<IOutsidePictures>() is not { } fetcher || services.GetService<MailSessions>() is not { } sessions || services.GetService<IMailServerFactory>() is null) return true;
        if (services.GetService<InboxWatcher>()?.IsBlocked(job.Account) == true) return false;          // a refused sign-in is not repeated
        if (await CachedMail.OfAsync(db, job.Owner, job.Account, job.Id, ct) is not { } cached) return true;
        var copies = cached.Copies.Where(c => c.GmailId == job.Id).ToList();
        if (!copies.Any(c => c.Role == "inbox") || copies.Any(c => c.Role is "trash" or "junk" or "sent" or "drafts")) return true;

        ThreadMail? mail;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Limit);
            await using var server = await sessions.OpenAsync(job.Owner, job.Account, limit.Token);
            if (server is null) return true;
            mail = (await server.ReadThreadAsync([CachedMail.RefOf(copies, job.Id)], limit.Token)).FirstOrDefault(m => m.Header.GmailId == job.Id);
        }
        if (mail is null || mail.Sent || mail.Spam || mail.Html is not { Length: > 0 } html || !MailShape.NeedsFrame(mail.Text, html)) return true;

        // the check comes first: nothing of a mail in doubt is ever asked
        IReadOnlyList<string> addresses = [];
        var judged = new LookBudget(SuspiciousMail.Budget).Run(looking =>
        {
            if (!SuspiciousMail.Is(mail.Header.From, mail.Authentication, html, spam: false, own: false, looking))
                addresses = [.. MailShape.OutsideAddresses(html, looking).Take(OutsidePictures.MaxPictures)];
        });
        if (!judged || addresses.Count == 0) return true;

        var have = await kept.OfAsync(job.Owner, job.Account, job.Id, addresses, ct);
        var missing = addresses.Where(a => !have.TryGetValue(a, out var picture) || picture is null).ToList();
        if (missing.Count == 0) return true;
        var room = OutsidePictures.TotalBytes - await kept.SizeOfAsync(job.Owner, job.Account, job.Id, ct);
        IReadOnlyDictionary<string, OutsidePicture?> fetched;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Limit);
            fetched = await fetcher.FetchAsync(missing, room, limit.Token);
        }
        ct.ThrowIfCancellationRequested();
        await kept.SaveAsync(job.Owner, job.Account, job.Id, fetched, ct);
        return missing.All(a => fetched.TryGetValue(a, out var picture) && picture is not null);
    }
}
