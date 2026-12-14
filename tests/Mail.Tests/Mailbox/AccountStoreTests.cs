using System.Text;
using Base.Accounts;
using Base.Data;
using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mail.Tests.Mailbox;

/// <summary>The stored connection: the app password is sealed and never stored, returned or logged in clear text (the row is read raw), and the factory opens it only for its owner.</summary>
[Collection(GreenMailCollection.Name)]
public sealed class AccountStoreTests(GreenMailFixture gm)
{
    private const string Password = "throwaway-app-password-1";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static AccountDetails Details(string address = "me@example.com", int imapPort = 993, string name = "Privat") => new(name, address, "imap.example.com", imapPort, "smtp.example.com", 465);

    [Fact]
    public async Task The_password_is_sealed_bound_to_the_account_and_neither_stored_nor_returned_in_clear()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var box = kit.App.Services.GetRequiredService<SecretBox>();
        var db = kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        var (owner, _) = await kit.AddPersonAsync("anna-seal", "member");

        var a = await store.AddAsync(owner, Details(), Password, null, Ct);
        var b = await store.AddAsync(owner, Details("second@example.com", name: "Arbeit"), "throwaway-app-password-2", null, Ct);

        // the row as the database holds it: every column as text, and the sealed bytes
        var raw = (await db.QueryAsync("select mail_account::text, secret from mail_account where id = $1 and owner_id = $2", r => (Text: r.GetString(0), Secret: r.GetFieldValue<byte[]>(1)), Ct, a.Id, owner)).Single();
        Assert.DoesNotContain(Password, raw.Text);
        Assert.False(raw.Secret.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)) >= 0);
        Assert.Equal(12 + 16 + Password.Length, raw.Secret.Length);   // nonce, tag, cipher text of SecretBox

        // what the store gives back names no password
        var account = await store.GetAsync(owner, a.Id, Ct);
        Assert.NotNull(account);
        Assert.Equal("me@example.com", account.Address);
        Assert.DoesNotContain(Password, account.ToString());
        var sealedA = await store.GetSealedAsync(owner, a.Id, Ct);
        var sealedB = await store.GetSealedAsync(owner, b.Id, Ct);
        Assert.DoesNotContain(Password, sealedA!.ToString());
        Assert.DoesNotContain(typeof(MailAccount).GetProperties(), p => p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name == "Secret");

        // bound to the ACCOUNT: a sealed value of account A opens for A, not for B, not for the owner's id
        Assert.Equal(Password, box.Decrypt(sealedA.Secret, a.Id));
        Assert.Null(box.Decrypt(sealedA.Secret, b.Id));
        Assert.Null(box.Decrypt(sealedA.Secret, owner));
        Assert.Equal("throwaway-app-password-2", box.Decrypt(sealedB!.Secret, b.Id));

        // a new password is sealed again with a new nonce; no password keeps the old one
        Assert.True(await store.UpdateAsync(owner, a.Id, Details(), Password, null, Ct));
        Assert.NotEqual(sealedA.Secret, (await store.GetSealedAsync(owner, a.Id, Ct))!.Secret);
        var keep = (await store.GetSealedAsync(owner, b.Id, Ct))!.Secret;
        Assert.True(await store.UpdateAsync(owner, b.Id, Details("second@example.com", name: "Arbeit 2"), null, null, Ct));
        Assert.Equal(keep, (await store.GetSealedAsync(owner, b.Id, Ct))!.Secret);
    }

    [Fact]
    public async Task A_person_has_several_accounts_and_nobody_reaches_another_persons()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var (a, _) = await kit.AddPersonAsync("anna-list", "member");
        var (b, _) = await kit.AddPersonAsync("ben-list", "member");
        Assert.Empty(await store.ListAsync(a, Ct));
        Assert.Empty(await store.ConnectedAccountsAsync(Ct));

        var first = await store.AddAsync(a, Details("work@example.com", name: "Arbeit"), Password, null, Ct);
        var second = await store.AddAsync(a, Details("home@example.com", name: "Privat"), Password, null, Ct);
        var other = await store.AddAsync(b, Details("work@example.com", name: "Arbeit"), Password, null, Ct);       // the same address for another person is fine

        Assert.Equal(["Arbeit", "Privat"], (await store.ListAsync(a, Ct)).Select(x => x.Name));
        Assert.Equal(new[] { first.Id, second.Id, other.Id }.Order(), (await store.ConnectedAccountsAsync(Ct)).Select(x => x.AccountId).Order());
        await Assert.ThrowsAsync<PostgresException>(() => store.AddAsync(a, Details("WORK@example.com"), Password, null, Ct));       // one person, one address once

        // another person's account is not found, whatever the call
        Assert.Null(await store.GetAsync(b, first.Id, Ct));
        Assert.Null(await store.GetSealedAsync(b, first.Id, Ct));
        Assert.False(await store.RenameAsync(b, first.Id, "Mine", Ct));
        Assert.False(await store.UpdateAsync(b, first.Id, Details(), null, null, Ct));
        Assert.False(await store.DeleteAsync(b, first.Id, Ct));
        Assert.NotNull(await store.GetAsync(a, first.Id, Ct));

        Assert.True(await store.RenameAsync(a, first.Id, "Büro", Ct));
        Assert.Equal("Büro", (await store.GetAsync(a, first.Id, Ct))!.Name);
        Assert.True(await store.DeleteAsync(a, first.Id, Ct));
        Assert.False(await store.DeleteAsync(a, first.Id, Ct));
        Assert.Equal([second.Id], (await store.ListAsync(a, Ct)).Select(x => x.Id));
    }

    [Fact]
    public async Task The_factory_has_no_mailbox_for_a_stranger_and_refuses_a_password_it_cannot_open()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var (owner, _) = await kit.AddPersonAsync("anna-factory", "member");
        var (stranger, _) = await kit.AddPersonAsync("ben-factory", "member");
        var account = await store.AddAsync(owner, Details(), Password, null, Ct);
        var factory = kit.App.Services.GetRequiredService<IMailServerFactory>();

        Assert.Null(await factory.OpenAsync(stranger, account.Id, Ct));            // not yours looks like not found
        Assert.Null(await factory.OpenAsync(owner, Guid.NewGuid(), Ct));
        Assert.Equal([new AccountRef(owner, account.Id)], await factory.ConnectedAccountsAsync(Ct));

        // another key (the key file was lost or replaced): a clear error, no connection attempt
        var log = new CaptureLog();
        var otherKey = new SecretBox(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()));
        var e = await Assert.ThrowsAsync<MailServerException>(() => new MailServerFactory(store, otherKey, log).OpenAsync(owner, account.Id, Ct));
        Assert.Equal("mail.secret_unreadable", e.Code);
        Assert.DoesNotContain(Password, log.Text + e);
    }

    [Fact]
    public async Task The_factory_opens_the_stored_mailbox_and_a_wrong_password_gives_a_clear_error_without_a_secret_in_the_log()
    {
        gm.RequireDocker();
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var box = kit.App.Services.GetRequiredService<SecretBox>();
        var log = new CaptureLog();
        var factory = new MailServerFactory(store, box, log, GreenMailFixture.Options);
        var (owner, _) = await kit.AddPersonAsync("anna-green", "member");
        var g = gm.NextAccount();
        var w = gm.NextAccount();
        const string wrong = "wrong-app-password-7";
        var good = await store.AddAsync(owner, new AccountDetails("Gut", g.Address, g.ImapHost, g.ImapPort, g.SmtpHost, g.SmtpPort), GreenMailFixture.Password, null, Ct);
        var bad = await store.AddAsync(owner, new AccountDetails("Schlecht", w.Address, w.ImapHost, w.ImapPort, w.SmtpHost, w.SmtpPort), wrong, null, Ct);

        await using (var server = await factory.OpenAsync(owner, good.Id, Ct))
        {
            Assert.NotNull(server);
            Assert.Contains(await server.FoldersAsync(Ct), f => f.Role == "inbox");
        }

        var e = await Assert.ThrowsAsync<MailServerException>(() => factory.OpenAsync(owner, bad.Id, Ct));
        Assert.Equal("mail.auth_failed", e.Code);
        Assert.Contains("app password", e.Message);
        Assert.Contains("mail.auth_failed", log.Text);   // the log says what happened ...
        Assert.DoesNotContain(wrong, log.Text + e);       // ... and never the password
        Assert.DoesNotContain(GreenMailFixture.Password, log.Text + e);
        Assert.DoesNotContain(bad.Address, log.Text);
    }

    private sealed class CaptureLog : ILogger
    {
        private readonly List<string> _lines = [];
        public string Text => string.Join('\n', _lines);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _lines.Add(formatter(state, exception));
            if (exception is not null) _lines.Add(exception.ToString());
        }
    }
}
