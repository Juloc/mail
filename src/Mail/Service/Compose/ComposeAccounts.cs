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
