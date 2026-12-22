using Base.Accounts;
using Base.Data;
using Base.Ui;
using Base.Web.Notifications;
using Base.Web.Settings;
using Mail.Logic;

namespace Mail.Outbox;

/// <summary>
/// The one notice about a mail that will not be sent (DECISIONS 38): through the base's <see cref="Notifier"/>, in the person's language, the reason in plain words and a link to the mail. It holds no address, no subject and no word
/// of the text. <c>told_at</c> is claimed first, so a mail is told about once, also when the app stopped between failing and telling.
/// </summary>
public sealed class OutboxNotice(DataSources data, Notifier notifier, SettingsStore settings, TextCatalog texts, TimeProvider clock, ILogger<OutboxNotice> log)
{
    public const string Kind = "mail.not_sent";

    /// <summary>Tells about every failed mail nobody was told about (or only <paramref name="only"/>); how many notices went out.</summary>
    public async Task<int> TellAsync(CancellationToken ct, Guid? only = null)
    {
        var due = await data.Write.QueryAsync("""
            update mail_outbox set told_at = $1 where state = 'failed' and told_at is null and ($2::uuid is null or id = $2)
            returning id, owner_id, coalesce(reason, 'unsure')
            """, static r => (Id: r.GetGuid(0), Owner: r.GetGuid(1), Reason: r.GetString(2)), ct, clock.GetUtcNow(), only);
        var sent = 0;
        var open = due.Select(d => d.Id).ToHashSet();
        try
        {
            foreach (var row in due)
            {
                try
                {
                    var set = await PersonTexts.ForAsync(texts, settings, row.Owner, ct);
                    await notifier.SendAsync(row.Owner, new NotificationDraft(Kind, PersonTexts.Plain(set, "outbox.notice_title"), PersonTexts.Plain(set, "outbox.reason." + row.Reason),
                        "/compose?outbox=" + row.Id.ToString("D"), "danger", "outbox-" + row.Id.ToString("N")), ct);
                    open.Remove(row.Id);
                    sent++;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning("The notice about outbox row {Id} could not be sent ({Kind}).", row.Id, e.GetType().Name);
                }
            }
        }
        finally
        {
            // not told (a fault, or the app stops): told in the next round
            if (open.Count > 0) await data.Write.ExecAsync("update mail_outbox set told_at = null where id = any($1)", CancellationToken.None, open.ToArray());
        }
        return sent;
    }
}
