using Base.Core;
using Mail.Data.Mailbox;

namespace Mail.Compose;

/// <summary>Which of the person's accounts a mail is written from (the "Von" choice). Only the caller's accounts are looked at: another person's id is "not found", like a gone one.</summary>
public static class ComposeAccounts
{
    public static Error NotConnected => Error.Conflict("mail.not_connected", "No mailbox is connected.");

    /// <summary>The chosen account, which must be the person's; none chosen gives the first by name (the person's default). A person without an account gets "not connected".</summary>
    public static async ValueTask<Result<MailAccount>> PickAsync(AccountStore? store, Guid owner, Guid? chosen, CancellationToken ct)
    {
        if (store is null) return NotConnected;
        if (chosen is { } id) return await store.GetAsync(owner, id, ct) is { } own ? own : Error.NotFound("mail.account_not_found", "No such account.");
        return (await store.ListAsync(owner, ct)).FirstOrDefault() is { } first ? first : NotConnected;
    }
}

/// <summary>"Entwurf", from the compose page and from a mail of the outbox: the mail goes into the drafts of the account. The mailbox not answering is one stable code, never its words.</summary>
internal static class Drafts
{
    public static async ValueTask<Result<uint>> SaveAsync(IServiceProvider services, Guid owner, Guid account, OutgoingMail mail, CancellationToken ct, TimeSpan? limit = null)
    {
        if (services.GetService(typeof(IMailServerFactory)) is not IMailServerFactory factory) return ComposeAccounts.NotConnected;
        using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (limit is { } time) within.CancelAfter(time);
        try
        {
            await using var server = await factory.OpenAsync(owner, account, within.Token);
            return server is null ? ComposeAccounts.NotConnected : await server.SaveDraftAsync(mail, within.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Error.Conflict("mail.server_failed", "The mailbox did not answer."); }
    }
}
