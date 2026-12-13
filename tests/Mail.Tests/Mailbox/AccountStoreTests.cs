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

    private static MailAccount Account(Guid owner, string address = "me@example.com", int imapPort = 993) => new(owner, address, "imap.example.com", imapPort, "smtp.example.com", 465, null);

    [Fact]
    public async Task The_password_is_sealed_and_neither_stored_nor_returned_in_clear()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var box = kit.App.Services.GetRequiredService<SecretBox>();
        var db = kit.App.Services.GetRequiredService<NpgsqlDataSource>();
        var owner = Guid.NewGuid();

        await store.SaveAsync(Account(owner), Password, Ct);

        // the row as the database holds it: every column as text, and the sealed bytes
        var raw = (await db.QueryAsync("select mail_account::text, secret from mail_account where owner_id = $1", r => (Text: r.GetString(0), Secret: r.GetFieldValue<byte[]>(1)), Ct, owner)).Single();
        Assert.DoesNotContain(Password, raw.Text);
        Assert.False(raw.Secret.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)) >= 0);
        Assert.Equal(12 + 16 + Password.Length, raw.Secret.Length);   // nonce, tag, cipher text of SecretBox

        // what the store gives back names no password
        var account = await store.GetAsync(owner, Ct);
        Assert.NotNull(account);
        Assert.Equal("me@example.com", account.Address);
        Assert.DoesNotContain(Password, account.ToString());
        var sealedRow = await store.GetSealedAsync(owner, Ct);
        Assert.DoesNotContain(Password, sealedRow!.ToString());
        Assert.DoesNotContain(typeof(MailAccount).GetProperties(), p => p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name == "Secret");

        // opened with the owner's id it is the password; with another id it is nothing (the value cannot be moved to another row), and a second save seals it again with a new nonce
        Assert.Equal(Password, box.Decrypt(sealedRow.Secret, owner));
        Assert.Null(box.Decrypt(sealedRow.Secret, Guid.NewGuid()));
        await store.SaveAsync(Account(owner), Password, Ct);
        Assert.NotEqual(sealedRow.Secret, (await store.GetSealedAsync(owner, Ct))!.Secret);
    }

    [Fact]
    public async Task Save_replaces_Delete_removes_and_the_connected_owners_are_listed()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Assert.Null(await store.GetAsync(a, Ct));
        Assert.Empty(await store.ConnectedOwnersAsync(Ct));

        await store.SaveAsync(Account(a), Password, Ct);
        await store.SaveAsync(Account(b, "other@example.com"), "throwaway-app-password-2", Ct);
        await store.SaveAsync(Account(a, "changed@example.com", 1993), Password, Ct);

        Assert.Equal(new[] { a, b }.Order(), (await store.ConnectedOwnersAsync(Ct)).Order());
        var changed = await store.GetAsync(a, Ct);
        Assert.Equal(("changed@example.com", 1993), (changed!.Address, changed.ImapPort));
        Assert.Equal("other@example.com", (await store.GetAsync(b, Ct))!.Address);

        Assert.True(await store.DeleteAsync(a, Ct));
        Assert.False(await store.DeleteAsync(a, Ct));
        Assert.Null(await store.GetAsync(a, Ct));
        Assert.Equal([b], await store.ConnectedOwnersAsync(Ct));
    }

    [Fact]
    public async Task The_factory_has_no_mailbox_for_a_stranger_and_refuses_a_password_it_cannot_open()
    {
        await using var kit = await AppKit.StartAsync();
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        var owner = Guid.NewGuid();
        await store.SaveAsync(Account(owner), Password, Ct);
        var factory = kit.App.Services.GetRequiredService<IMailServerFactory>();

        Assert.Null(await factory.OpenAsync(Guid.NewGuid(), Ct));
        Assert.Equal([owner], await factory.ConnectedOwnersAsync(Ct));

        // another key (the key file was lost or replaced): a clear error, no connection attempt
        var log = new CaptureLog();
        var otherKey = new SecretBox(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()));
        var e = await Assert.ThrowsAsync<MailServerException>(() => new MailServerFactory(store, otherKey, log).OpenAsync(owner, Ct));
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
        var good = gm.NextAccount();
        var bad = gm.NextAccount();
        const string wrong = "wrong-app-password-7";
        await store.SaveAsync(good, GreenMailFixture.Password, Ct);
        await store.SaveAsync(bad, wrong, Ct);

        await using (var server = await factory.OpenAsync(good.OwnerId, Ct))
        {
            Assert.NotNull(server);
            Assert.Contains(await server.FoldersAsync(Ct), f => f.Role == "inbox");
        }

        var e = await Assert.ThrowsAsync<MailServerException>(() => factory.OpenAsync(bad.OwnerId, Ct));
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
