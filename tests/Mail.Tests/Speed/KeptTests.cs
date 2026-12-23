using Base.Accounts;
using Base.Core;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mail.Tests.Speed;

/// <summary>One signed-in connection per account stays ready all the time (the owner's fault: the first opening of the day was slow).</summary>
public sealed class KeptTests
{
    private static MailSessions Sessions(SpeedKit s, FakeClock clock) => new(s.Kit.App.Services.GetRequiredService<IMailServerFactory>(),
        s.Kit.App.Services.GetRequiredService<AccountStore>(), clock, NullLogger<MailSessions>.Instance);

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    private static bool AllReady(MailSessions m, SpeedKit s, int count = 1) => s.Accounts.All(a => m.Ready(s.Owner, a) == count);

    [Fact]
    public async Task The_start_signs_every_account_in_and_the_first_opening_asks_without_a_sign_in()
    {
        await using var s = await SpeedKit.StartAsync();
        await using var sessions = Sessions(s, new FakeClock());
        sessions.Keep();
        await UntilAsync(() => AllReady(sessions, s));
        Assert.Equal(3, s.Imap.SignIns);

        s.Imap.Reset();
        await using (var server = await sessions.OpenAsync(s.Owner, s.Accounts[0], default)) await server!.RolesAsync(default);
        Assert.Equal(0, s.Imap.SignIns);
        Assert.Equal(0, s.Imap.Commands);          // even the folders are known
    }

    [Fact]
    public async Task The_first_connection_stays_and_only_the_second_one_closes_after_the_idle_time()
    {
        await using var s = await SpeedKit.StartAsync();
        var clock = new FakeClock();
        await using var sessions = Sessions(s, clock);
        sessions.Keep();
        await UntilAsync(() => AllReady(sessions, s));
        await using (var one = await sessions.OpenAsync(s.Owner, s.Accounts[0], default))
        await using (var two = await sessions.OpenAsync(s.Owner, s.Accounts[0], default)) { }
        Assert.Equal(2, sessions.Ready(s.Owner, s.Accounts[0]));

        clock.Advance(MailSessions.Idle + TimeSpan.FromMinutes(1));
        await UntilAsync(() => sessions.Ready(s.Owner, s.Accounts[0]) == 1);
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromHours(3));
            await Task.Delay(200);
        }
        await UntilAsync(() => AllReady(sessions, s));
        await UntilAsync(() => s.Imap.Open == 3);
    }

    [Fact]
    public async Task A_lost_connection_is_replaced_without_anyone_asking()
    {
        await using var s = await SpeedKit.StartAsync();
        var clock = new FakeClock();
        await using var sessions = Sessions(s, clock);
        sessions.Keep();
        await UntilAsync(() => AllReady(sessions, s));

        s.Imap.DropConnections();
        s.Imap.Reset();
        clock.Advance(TimeSpan.FromMinutes(5));          // the next look asks them, finds them gone and signs in anew
        await UntilAsync(() => s.Imap.SignIns >= 3 && AllReady(sessions, s));
    }

    [Fact]
    public async Task A_refused_sign_in_is_tried_again_only_after_a_growing_pause_and_a_new_password_is_tried_at_once()
    {
        await using var s = await SpeedKit.StartAsync();
        var store = s.Kit.App.Services.GetRequiredService<AccountStore>();
        var clock = new FakeClock();
        await using var sessions = Sessions(s, clock);
        await store.UpdateAsync(s.Owner, s.Accounts[1], new AccountDetails("Box 2", SpeedKit.Addresses[1], "127.0.0.1", s.Imap.Port, "127.0.0.1", 465), "wrong-made-up-password", null, default);
        sessions.Keep();
        await UntilAsync(() => sessions.Ready(s.Owner, s.Accounts[0]) == 1 && sessions.Ready(s.Owner, s.Accounts[2]) == 1);
        await Task.Delay(1000);          // the refused account's try has ended
        int Tries() { lock (s.Imap.Log) return s.Imap.Log.Count(l => l is "AUTHENTICATE" or "LOGIN"); }

        // a click within a minute gets the refusal without a sign-in
        s.Imap.Reset();
        var refused = await Assert.ThrowsAsync<MailServerException>(() => sessions.OpenAsync(s.Owner, s.Accounts[1], default));
        Assert.Equal("mail.auth_failed", refused.Code);
        Assert.Equal(0, s.Imap.Commands);

        // no new try for the first quarter of an hour
        for (var i = 0; i < 14; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Task.Delay(30); }
        Assert.Equal(0, Tries());
        for (var i = 0; i < 3; i++) { clock.Advance(TimeSpan.FromMinutes(1)); await Task.Delay(200); }
        await UntilAsync(() => Tries() > 0);

        await store.UpdateAsync(s.Owner, s.Accounts[1], new AccountDetails("Box 2", SpeedKit.Addresses[1], "127.0.0.1", s.Imap.Port, "127.0.0.1", 465), GmailImap.Password, null, default);
        sessions.Drop(s.Accounts[1]);
        await UntilAsync(() => sessions.Ready(s.Owner, s.Accounts[1]) == 1);
    }
}
