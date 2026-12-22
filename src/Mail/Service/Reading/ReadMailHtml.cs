using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Reading;

/// <summary>The HTML of one mail with its own pictures inside, for the locked frame: from the memory the reading page filled a moment ago, else from the mailbox. Only a mail of the person's own account; anything else is "not found". Marks nothing as read.</summary>
[NoTool("the HTML is for the frame of the person's page; the AI reads the text with read_mail")]
public sealed class ReadMailHtml(NpgsqlDataSource db, IServiceProvider services, HtmlStore frames, ReadLimits limits) : Service<MailHtmlQuery, string>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    protected override async ValueTask<Result<string>> Run(Call<MailHtmlQuery> c)
    {
        var q = c.In;
        if (!ConversationQuery.IsId(q.Id)) return ReadConversation.NotThere;
        if (frames.Get(c.UserId, q.Account, q.Id) is { } kept) return kept;           // kept under this person and account only
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return ReadConversation.NotThere;
        if (services.GetService<IMailServerFactory>() is not { } factory) return MailAccess.NotConnected;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
        limit.CancelAfter(limits.Read);
        try
        {
            await using var server = await factory.OpenAsync(c.UserId, q.Account, limit.Token);
            if (server is null) return ReadConversation.NotThere;
            var mail = (await server.ReadThreadAsync([CachedMail.RefOf(cached.Copies, q.Id)], limit.Token)).FirstOrDefault(m => m.Header.GmailId == q.Id);
            if (mail?.Html is not { Length: > 0 } html) return ReadConversation.NotThere;
            var whole = MailShape.WithPictures(html, mail.Pictures);
            frames.Put(c.UserId, q.Account, q.Id, whole);
            return whole;
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { return MailAccess.Slow; }
        catch (MailServerException e) { return ReadConversation.Failed(e); }
    }
}
