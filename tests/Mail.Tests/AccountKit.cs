using Mail.Data.Mailbox;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests;

internal static class AccountKit
{
    /// <summary>The throwaway app password every test account is sealed with (made up, localhost only).</summary>
    public const string Password = "throwaway-app-password";

    /// <summary>Connects an account of a person through the store (no connect page yet): a made-up address, the sealed throwaway password.</summary>
    public static Task<MailAccount> AddAccountAsync(this AppKit kit, Guid owner, string address = "me@example.com", string name = "Privat", string cleanup = Cleanup.Off) =>
        kit.App.Services.GetRequiredService<AccountStore>().AddAsync(owner, new AccountDetails(name, address, "imap.example.com", 993, "smtp.example.com", 465, cleanup), Password, null, CancellationToken.None);
}
