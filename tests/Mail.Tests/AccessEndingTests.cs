using Base.Accounts;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests;

/// <summary>A person whose access ends (C-32): no mailbox of theirs is opened any more, and nothing that waited to leave leaves. Every value is made up.</summary>
public sealed class AccessEndingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AppKit Kit, Guid Anna, MailAccount Account)> StartAsync()
    {
        var kit = await AppKit.StartAsync(background: false);
        var (anna, _) = await kit.AddPersonAsync("anna", "member");
        return (kit, anna, await kit.AddAccountAsync(anna));
    }

    [Fact]
    public async Task A_mailbox_of_a_person_whose_access_does_not_hold_is_not_opened()
    {
        var (kit, anna, account) = await StartAsync();
        await using var _ = kit;
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var data = kit.App.Services.GetRequiredService<DataSources>();
        Assert.Single(await store.ConnectedAccountsAsync(Ct));
        Assert.NotNull(await store.GetSealedAsync(anna, account.Id, Ct));

        foreach (var (end, back) in new[] { ("hub_ended_at = now()", "hub_ended_at = null"), ("state = 'blocked'", "state = 'active'") })
        {
            await data.Write.ExecAsync($"update users set {end} where id = $1", Ct, anna);
            Assert.Empty(await store.ConnectedAccountsAsync(Ct));
            Assert.Null(await store.GetSealedAsync(anna, account.Id, Ct));
            await data.Write.ExecAsync($"update users set {back} where id = $1", Ct, anna);
            Assert.Single(await store.ConnectedAccountsAsync(Ct));
        }
    }

    [Fact]
    public async Task What_waited_to_leave_stays_when_the_access_ends()
    {
        var (kit, anna, account) = await StartAsync();
        await using var _ = kit;
        var data = kit.App.Services.GetRequiredService<DataSources>();
        var (waiting, unsure) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var (id, doubt) in new[] { (waiting, 0), (unsure, 1) })
            await data.Write.ExecAsync("insert into mail_outbox (id, owner_id, account_id, payload, message_id, due_at, unsure) values ($1, $2, $3, '{}', $4, now() + interval '1 hour', $5)", Ct, id, anna, account.Id, id + "@example.com", (short)doubt);

        await using (var tx = await SqlTx.BeginAsync(data.Write, Ct))
        {
            foreach (var hook in kit.App.Services.GetServices<IAccessEnding>()) await hook.EndAsync(tx, anna, Ct);
            await tx.CommitAsync(Ct);
        }

        var rows = await data.Write.QueryAsync("select id, state, reason from mail_outbox where owner_id = $1", static r => (Id: r.GetGuid(0), State: r.GetString(1), Reason: r.GetString(2)), Ct, anna);
        Assert.Equal(("failed", "access_ended"), rows.Where(r => r.Id == waiting).Select(r => (r.State, r.Reason)).Single());
        Assert.Equal(("failed", "unsure"), rows.Where(r => r.Id == unsure).Select(r => (r.State, r.Reason)).Single());
    }
}
