using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Mail.Data.Mailbox;

namespace Mail.Tools;

/// <summary>
/// What every tool of slice C shares: opening the person's mailbox through <see cref="IMailServerFactory"/> (never the server itself), the one error for "no mailbox", and the plain-text view of a mail.
/// The factory is asked for at the moment of the call, not at the start, so the app starts whatever registers it (slice A in the app, the fake in a test).
/// </summary>
internal static partial class MailAccess
{
    /// <summary>The longest text of a mail a read tool hands out (the tool door cuts every answer at 32000 characters anyway).</summary>
    public const int MaxText = 20_000;

    /// <summary>How long a tool waits for Gmail when it must open the mailbox live. The AI app gives up after 15 s, so a slow Gmail gets a clear answer first (<see cref="Slow"/>).</summary>
    public static readonly TimeSpan LiveLimit = TimeSpan.FromSeconds(10);

    /// <summary>Gmail did not answer within <see cref="LiveLimit"/>.</summary>
    public static Error Slow => new(ErrorKind.GatewayTimeout, "mail.slow", "Gmail answered too slowly. Try again in a moment.");

    /// <summary>
    /// Runs a live part (opening the mailbox and asking it) under <see cref="LiveLimit"/>: the work gets a token that fires after the limit. When the limit fired (not the caller's own cancel) the answer is <see cref="Slow"/>;
    /// the caller's own cancel stays a cancellation.
    /// </summary>
    public static async ValueTask<Result<T>> LiveAsync<T>(Func<CancellationToken, ValueTask<Result<T>>> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LiveLimit);
        try { return await work(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested) { return Slow; }
    }

    public static Error NotConnected => Error.Conflict("mail.not_connected", "No mailbox is connected for this person.");

    /// <summary>The person has several accounts and the call did not say which one it means (the answer names the choices).</summary>
    public static Error AccountNeeded(IEnumerable<MailAccount> accounts) =>
        Error.Invalid("mail.account_needed", "This person has several accounts. Pass \"account\" with one of: " + string.Join(", ", accounts.Select(a => a.Address)));

    /// <summary>The person turned the AI's cleaning up off for this mailbox (Cleanup.Off): nothing is proposed and nothing is moved.</summary>
    public static Error CleanupOff => Error.Conflict("mail.cleanup_off", "The person has switched off the AI's cleaning up for this mailbox. Do not propose moves here.");

    /// <summary>A move into the trash deletes data (Gmail empties it after 30 days): it is never a routine move of a proposal; the dangerous tool for it is <c>trash_mail</c>.</summary>
    public static Error UseTrashMail => Error.Conflict("proposal.use_trash_mail", "Moving mail into the trash deletes data and is not done with a move proposal. Use trash_mail for it.");

    public static Error NoSuchFolder => Error.NotFound("mail.no_such_folder", "No such folder in this account. Use a folder id from list_folders; never invent one.");

    /// <summary>The account is not one of this person's: not found and not yours look the same.</summary>
    public static Error AccountNotFound => Error.NotFound("mail.account_not_found", "No such account.");

    /// <summary>
    /// The person's accounts a call is about: the one named by <paramref name="account"/> (its address or its id), else all of them. Only the caller's accounts are ever listed (the store names the owner),
    /// so an account of another person is "not found". A person without any account gets <see cref="NotConnected"/>.
    /// </summary>
    public static async ValueTask<Result<IReadOnlyList<MailAccount>>> AccountsAsync(IServiceProvider services, Guid ownerId, string? account, CancellationToken ct)
    {
        if (services.GetService(typeof(AccountStore)) is not AccountStore store) return NotConnected;
        var all = await store.ListAsync(ownerId, ct);
        if (all.Count == 0) return NotConnected;
        var name = account?.Trim();
        if (string.IsNullOrEmpty(name)) return all.ToList();
        var found = all.FirstOrDefault(a => (Guid.TryParse(name, out var id) && a.Id == id) || string.Equals(a.Address, name, StringComparison.OrdinalIgnoreCase));
        return found is null ? AccountNotFound : new[] { found };
    }

    /// <summary>Exactly one account: the one named, else the only one the person has; with several and none named the call must say which (<see cref="AccountNeeded"/>).</summary>
    public static async ValueTask<Result<MailAccount>> OneAsync(IServiceProvider services, Guid ownerId, string? account, CancellationToken ct)
    {
        var accounts = await AccountsAsync(services, ownerId, account, ct);
        if (!accounts.Ok) return accounts.Error!;
        return accounts.Value.Count == 1 ? accounts.Value[0] : AccountNeeded(accounts.Value);
    }

    /// <summary>
    /// The account a proposal goes through: the one named, else the only one. With several and none named a reply goes out from the account that received the mail it answers
    /// (<paramref name="answered"/>: folder and UID, looked up in the person's header cache; one account only, else it is unknown); a new mail, or a reply whose mail is unknown, must say which (<see cref="AccountNeeded"/>).
    /// </summary>
    public static async ValueTask<Result<MailAccount>> SenderAsync(IServiceProvider services, SqlTx tx, Guid ownerId, string? account, MailRef? answered, CancellationToken ct)
    {
        var accounts = await AccountsAsync(services, ownerId, account, ct);
        if (!accounts.Ok) return accounts.Error!;
        if (accounts.Value.Count == 1) return accounts.Value[0];
        if (answered is not null && !string.IsNullOrWhiteSpace(answered.Folder) && answered.Uid > 0)
        {
            var ids = await tx.QueryAsync("select distinct account_id from mail_header where owner_id = $1 and folder_id = $2 and uid = $3", r => r.GetGuid(0), ct, ownerId, answered.Folder.Trim(), (long)answered.Uid);
            if (ids.Count == 1 && accounts.Value.FirstOrDefault(a => a.Id == ids[0]) is { } found) return found;
        }
        return AccountNeeded(accounts.Value);
    }

    /// <summary>The address of the person's account, for a card; empty when it is not theirs or gone.</summary>
    public static async ValueTask<string> AddressOfAsync(IServiceProvider services, Guid ownerId, Guid accountId, CancellationToken ct) =>
        services.GetService(typeof(AccountStore)) is AccountStore store && await store.GetAsync(ownerId, accountId, ct) is { } a ? a.Address : "";

    /// <summary>The mailbox of one account of the person, or null when there is none like it (or the app has no factory yet).</summary>
    public static async ValueTask<IMailServer?> OpenAsync(IServiceProvider services, Guid ownerId, Guid accountId, CancellationToken ct) =>
        services.GetService(typeof(IMailServerFactory)) is IMailServerFactory factory ? await factory.OpenAsync(ownerId, accountId, ct) : null;

    /// <summary>The header of one mail, or null when the folder holds no mail with that UID (asked for just this one: the list since the UID before it, one entry).</summary>
    public static async Task<MailHeader?> FindAsync(IMailServer server, string folderId, uint uid, CancellationToken ct)
    {
        if (uid == 0) return null;
        var found = await server.HeadersAsync(folderId, uid - 1, 1, ct);
        return found.FirstOrDefault(h => h.Uid == uid && h.FolderId == folderId);
    }

    /// <summary>
    /// The header of a mail that is about to be moved, only when it is still the SAME mail: the server's Gmail id for that UID must be the one that was meant. A server may give a folder new numbers (UIDVALIDITY), and then a
    /// remembered UID names another mail. No known id, no mail or another id: null, and the caller moves nothing (DECISIONS 36).
    /// </summary>
    public static async Task<MailHeader?> FindSameAsync(IMailServer server, string folderId, uint uid, string gmailId, CancellationToken ct) =>
        gmailId.Length > 0 && await FindAsync(server, folderId, uid, ct) is { } h && h.GmailId == gmailId ? h : null;

    /// <summary>The text of a mail for a model: the plain part, else the HTML part with its tags taken out. Never longer than <see cref="MaxText"/>.</summary>
    public static (string Text, bool Cut) PlainText(MailBody body)
    {
        var text = body.Text ?? (body.Html is null ? "" : FromHtml(body.Html));
        return text.Length > MaxText ? (text[..MaxText], true) : (text, false);
    }

    private static string FromHtml(string html)
    {
        var s = Dropped().Replace(html, " ");
        s = Breaks().Replace(s, "\n");
        s = Tags().Replace(s, "");
        s = WebUtility.HtmlDecode(s);
        return Blanks().Replace(s, "\n\n").Trim();
    }

    [GeneratedRegex(@"<(script|style|head)\b.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Dropped();

    [GeneratedRegex(@"<(br|/p|/div|/li|/tr|/h[1-6])\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex Breaks();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t\r]*\n(?:[ \t\r]*\n)+", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Blanks();
}
