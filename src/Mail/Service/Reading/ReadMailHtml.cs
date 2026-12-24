using Base.Core;
using Base.Service;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Reading;

/// <summary>The HTML of one mail with its own pictures inside, for the locked frame: from the memory the reading page filled a moment ago, else from the mailbox. Only a mail of the person's own account; anything else is "not found". Marks nothing as read.</summary>
[NoTool("the HTML is for the frame of the person's page; the AI reads the text with read_mail")]
public sealed class ReadMailHtml(NpgsqlDataSource db, IServiceProvider services, HtmlStore frames, FrameMailboxes mailboxes, ReadLimits limits, PictureStore pictures, PictureBuilds builds, KeptPictures keptAhead, ILogger<ReadMailHtml> log) : Service<MailHtmlQuery, MailHtml>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    protected override async ValueTask<Result<MailHtml>> Run(Call<MailHtmlQuery> c)
    {
        var html = await ReadAsync(c);
        if (!html.Ok) return html.Error!;
        var plain = html.Value!;
        // the fetcher is asked only for a mail this person may read (the read above said so), and only when the frame asks for the pictures
        if (!c.In.Pictures || services.GetService<IOutsidePictures>() is not { } fetcher) return new MailHtml(plain.Html, Own: Own(plain));
        try
        {
            var with = await MailPictures.IntoAsync(plain, c.UserId, c.In.Account, fetcher, pictures, builds, c.Ct,
                ahead: (addresses, ct) => keptAhead.OfAsync(c.UserId, c.In.Account, c.In.Id, addresses, ct));          // fetched when the mail arrived (decision 62): asked of nobody
            return new MailHtml(plain.Html, with, Own(plain));
        }
        // whatever goes wrong with the pictures, the frame gets the mail: an error page would take the readable one's place
        catch (Exception e) when (!c.Ct.IsCancellationRequested)
        {
            log.LogWarning("The pictures of a mail could not be put in: {Error}", e.GetType().Name);
            return new MailHtml(plain.Html, Own: Own(plain));
        }
    }

    private static MarkedMail? Own(MarkedMail mail) => mail.Pictures.Count == 0 ? null : mail;

    private async ValueTask<Result<MarkedMail>> ReadAsync(Call<MailHtmlQuery> c)
    {
        var q = c.In;
        if (!ConversationQuery.IsId(q.Id)) return ReadConversation.NotThere;
        if (frames.Get(c.UserId, q.Account, q.Id) is { } kept) return kept;           // kept under this person and account only
        if (services.GetService<MailMemory>()?.Get(c.UserId, q.Account, q.Id) is { Html: { Length: > 0 } known } remembered) return Keep(c, MailShape.Marked(known, remembered.Pictures));
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return ReadConversation.NotThere;
        if (services.GetService<IMailServerFactory>() is null || services.GetService<MailSessions>() is not { } sessions) return MailAccess.NotConnected;

        // the frames of one page ask at once: one mailbox for all of them, one after the other
        await using var turn = await mailboxes.WaitAsync(c.UserId, q.Account, c.Ct);
        if (frames.Get(c.UserId, q.Account, q.Id) is { } meanwhile) return meanwhile;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
        limit.CancelAfter(limits.FrameWait);          // from here: waiting for the others is not this mail's time
        try
        {
            if ((turn.Server ??= await sessions.OpenAsync(c.UserId, q.Account, limit.Token)) is not { } server) return ReadConversation.NotThere;
            IReadOnlyList<ThreadMail> read;
            try { read = await server.ReadThreadAsync([CachedMail.RefOf(cached.Copies, q.Id)], limit.Token); }
            catch
            {
                await turn.DropAsync();
                throw;
            }
            var mail = read.FirstOrDefault(m => m.Header.GmailId == q.Id);
            if (mail?.Html is not { Length: > 0 } html) return ReadConversation.NotThere;
            services.GetService<MailMemory>()?.Put(c.UserId, q.Account, mail);
            return Keep(c, MailShape.Marked(html, mail.Pictures));
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { return MailAccess.Slow; }
        catch (MailServerException e) { return ReadConversation.Failed(e); }
    }

    private MarkedMail Keep(Call<MailHtmlQuery> c, MarkedMail html)
    {
        frames.Put(c.UserId, c.In.Account, c.In.Id, html);
        return html;
    }
}
