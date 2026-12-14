using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Compose;

/// <summary>
/// Saves what the person wrote to the "Entwürfe" folder of the account it is written from (the chosen one, else the first by name) (<c>SaveDraftAsync</c>). Returns the UID of the draft. Execute: the mailbox is the store, nothing of Mail's own database.
/// The mailbox factory comes from slice A; it is asked when the service runs, so the app starts without it.
/// </summary>
[NoTool("the AI proposes; it never writes drafts")]
public sealed class SaveDraft(IServiceProvider services) : Service<ComposeInput, uint>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write");

    protected override Error? Validate(ComposeInput input) => ComposeChecks.Check(input, requireTo: false).Error;

    protected override async ValueTask<Result<uint>> Run(Call<ComposeInput> c)
    {
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), c.UserId, c.In.AccountId, c.Ct);
        if (!from.Ok) return from.Error!;
        if (services.GetService<IMailServerFactory>() is not { } factory) return ComposeAccounts.NotConnected;
        await using var server = await factory.OpenAsync(c.UserId, from.Value.Id, c.Ct);
        if (server is null) return ComposeAccounts.NotConnected;
        try { return await server.SaveDraftAsync(c.In.ToMail(), c.Ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return Error.Conflict("mail.server_failed", "The mailbox did not answer."); }
    }
}
