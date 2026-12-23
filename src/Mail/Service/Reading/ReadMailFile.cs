using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Reading;

/// <summary>
/// One file of one mail for a download: the mail is found by its id in the person's own account, the part must be a file of exactly that mail; anything else is "not found". Read from the mailbox for this one answer, never stored.
/// </summary>
[NoTool("a download for the person; the AI gets the names and sizes of files only")]
public sealed class ReadMailFile(NpgsqlDataSource db, IServiceProvider services, ReadLimits limits) : Service<MailFileQuery, MailFile>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.read");

    protected override async ValueTask<Result<MailFile>> Run(Call<MailFileQuery> c)
    {
        var q = c.In;
        if (!ConversationQuery.IsId(q.Id) || q.Part is not { Length: > 0 and <= 40 } || !q.Part.All(x => char.IsAsciiLetterOrDigit(x) || x == '.')) return ReadConversation.NotThere;
        if (await CachedMail.OfAsync(db, c.UserId, q.Account, q.Id, c.Ct) is not { } cached) return ReadConversation.NotThere;
        if (services.GetService<IMailServerFactory>() is null || services.GetService<MailSessions>() is not { } sessions) return MailAccess.NotConnected;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
        limit.CancelAfter(limits.File);
        try
        {
            await using var server = await sessions.OpenAsync(c.UserId, q.Account, limit.Token);
            if (server is null) return ReadConversation.NotThere;
            if (await server.FileAsync(CachedMail.RefOf(cached.Copies, q.Id), q.Part, limit.Token) is not { } file) return ReadConversation.NotThere;
            return file;
        }
        catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { return MailAccess.Slow; }
        catch (MailServerException e) { return ReadConversation.Failed(e); }
    }
}
