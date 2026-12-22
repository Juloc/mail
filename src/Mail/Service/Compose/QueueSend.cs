using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Mail.Outbox;

namespace Mail.Compose;

/// <summary>
/// "Senden": the mail is stored in the person's outbox and leaves after <see cref="OutboxWorker.Delay"/> (ten seconds), so the toast's "Rückgängig" can still take it back (P4). Returns the id that <see cref="UndoSend"/> takes.
/// The row names its owner (DATA-01) and the account it leaves through (the chosen one, else the first by name). Never logs what is in the mail.
/// </summary>
[NoTool("the AI sends through send_proposal")]
public sealed class QueueSend(TimeProvider clock, IServiceProvider services) : Service<ComposeInput, Guid>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(ComposeInput input) => ComposeChecks.Check(input, requireTo: true).Error;

    protected override async ValueTask<Result<Guid>> Run(Call<ComposeInput> c)
    {
        var from = await ComposeAccounts.PickAsync(services.GetService<AccountStore>(), c.UserId, c.In.AccountId, c.Ct);
        if (!from.Ok) return from.Error!;
        return await OutboxStore.AddAsync(c.Tx, c.UserId, from.Value.Id, c.In.ToMail(), clock.GetUtcNow().Add(OutboxWorker.Delay), c.Ct, c.In.Key);
    }
}
