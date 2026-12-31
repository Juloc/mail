using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tools;

namespace Mail.Mailboxes;

// The AI's mailbox tools: what a person does on the settings page, except typing the app password (TOOL-04). A tool never takes a password and never gives one back: the check opens the mailbox with the stored one
// (MailboxChecker, only for its owner), and no answer, error or history line holds the password or the sealed secret. Every statement names the owner (DATA-01, DATA-03).

/// <summary>Keeps the menu's memory in step with a person's mailboxes ("Aufräumen" and "Gutscheine" show only for a mailbox that has a level or a coupon source).</summary>
internal static class MailboxMenus
{
    public static void Set(Guid owner, IReadOnlyList<MailAccount> accounts)
    {
        Tools(owner, accounts);
        Mail.Inbox.BoxMenu.Keep(owner, accounts);
    }

    private static void Tools(Guid owner, IReadOnlyList<MailAccount> accounts)
    {
        Mail.Tidy.TidyMenu.Set(owner, accounts.Any(a => a.Cleanup != Cleanup.Off));
        Mail.Coupons.CouponMenu.Set(owner, accounts.Any(a => a.CouponFolder.Length > 0 || a.CouponPromos));
    }

    /// <summary>The same, read inside the caller's transaction, so a change not committed yet counts; the accounts of the menu too.</summary>
    public static async ValueTask SetAsync(Base.Data.SqlTx tx, Guid owner, CancellationToken ct)
    {
        Tools(owner, await tx.QueryAsync("select cleanup, coupon_folder, coupon_promos from mail_account where owner_id = $1", static r => new MailAccount(Guid.Empty, Guid.Empty, "", "", "", 0, "", 0, null, Cleanup: r.GetString(0), CouponFolder: r.GetString(1), CouponPromos: r.GetBoolean(2)), ct, owner));
        Mail.Inbox.BoxMenu.Set(owner, await tx.QueryAsync(Mail.Inbox.BoxMenu.Sql, Mail.Inbox.BoxMenu.Read, ct, owner));
    }
}

/// <param name="Account">The mailbox's address or id, as list_folders gives it. Left out when the person has only one.</param>
public sealed record CheckMailboxInput(string? Account = null)
{
    public Error? Check()
    {
        var v = new Validator();
        v.OptionalText("account", Account, 200);
        return v.Error;
    }
}

/// <param name="Account">The address of the mailbox that was opened.</param>
/// <param name="Unread">How many mails are unread in its inbox.</param>
public sealed record MailboxStatus(string Account, int Unread);

/// <summary>
/// "Prüfen" for the AI: opens a stored mailbox with its STORED password (never a typed one: the input has no such field) and counts the unread mails of the inbox, or answers with the error code of what went wrong
/// (<c>mailbox.auth_failed</c>, <c>mailbox.imap_disabled</c>, <c>mailbox.tls_failed</c>, <c>mailbox.unreachable</c>, <c>mailbox.failed</c>). It sets the time of the last check. Never a word of the secret in an answer, and Gmail answers within the limit or the answer is <c>mail.slow</c>.
/// </summary>
[Tool]
public sealed class CheckMailbox(IServiceProvider services, MailboxChecker checker, AccountStore store, TimeProvider clock) : Service<CheckMailboxInput, MailboxStatus>
{
    public override ServiceInfo Info => new(Op.Execute, "mail.write") { GoesOut = false };

    protected override Error? Validate(CheckMailboxInput input) => input.Check();

    protected override async ValueTask<Result<MailboxStatus>> Run(Call<CheckMailboxInput> c)
    {
        var account = await MailAccess.OneAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!account.Ok) return account.Error!;
        var a = account.Value;
        var unread = await MailAccess.LiveAsync(async ct => await checker.CheckAsync(c.UserId, a.Id, a, "", ct), c.Ct);          // "": the stored password of this person's own account
        if (!unread.Ok) return unread.Error!;
        // the time of the last check, written as the page's "Prüfen" writes it (an execute service has no transaction of its own)
        await store.CheckedAsync(c.UserId, a.Id, clock.GetUtcNow(), c.Ct);
        return new MailboxStatus(a.Address, unread.Value);
    }
}

/// <summary>What changes about a mailbox; whatever is left out stays as it is. At least one thing must be given.</summary>
/// <param name="Account">The mailbox's address or id, as list_folders gives it. Left out when the person has only one.</param>
/// <param name="Name">The name shown for the mailbox, at most 40 characters.</param>
/// <param name="Cleanup">How far the AI may tidy this mailbox: "auto", "review" or "off".</param>
/// <param name="CouponFolder">The id of a label the AI reads for coupons, as list_folders gives it; "" for none.</param>
/// <param name="CouponPromos">Whether the AI also reads Gmail's tab "Werbung" for coupons.</param>
public sealed record MailboxOptions(string? Account = null, string? Name = null, string? Cleanup = null, string? CouponFolder = null, bool? CouponPromos = null)
{
    public Error? Check()
    {
        var v = new Validator();
        v.OptionalText("account", Account, 200);
        if (Name is not null) v.Text("name", Name.Trim(), 40);
        if (Cleanup is not null) v.OneOf("cleanup", Cleanup, Data.Mailbox.Cleanup.All);
        if (CouponFolder is not null && CouponFolder.Trim().Length > 200) v.Fail("couponFolder", Validator.TooLong);
        if (v.Ok && Name is null && Cleanup is null && CouponFolder is null && CouponPromos is null) return Error.Invalid("mailbox.nothing", "Say what to change: name, cleanup, couponFolder or couponPromos.");
        return v.Error;
    }
}

/// <param name="Id">The id of this change; <c>undo_mailbox_options</c> takes it.</param>
/// <param name="Account">The address of the mailbox.</param>
public sealed record MailboxOptionsChange(Guid Id, string Account, string Name, string Cleanup, string CouponFolder, bool CouponPromos);

/// <summary>
/// Renames a mailbox and sets how far the AI may tidy it and where it looks for coupons: the same fields the settings dialog has, without the address and without the password. The coupon source must be a label of this mailbox
/// (in Mail's copy). The values it replaces are kept, so <c>undo_mailbox_options</c> puts them back. A call that changes nothing is an error (<c>mailbox.unchanged</c>), never "ok".
/// </summary>
[Tool]
public sealed class SetMailboxOptions(IServiceProvider services, AccountStore store) : Service<MailboxOptions, MailboxOptionsChange>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, GoesOut = false, ForeignText = true };

    protected override Error? Validate(MailboxOptions input) => input.Check();

    protected override async ValueTask<Result<MailboxOptionsChange>> Run(Call<MailboxOptions> c)
    {
        var account = await MailAccess.OneAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!account.Ok) return account.Error!;
        var before = account.Value;
        var name = c.In.Name?.Trim() ?? before.Name;
        var cleanup = c.In.Cleanup ?? before.Cleanup;
        var folder = c.In.CouponFolder?.Trim() ?? before.CouponFolder;
        var promos = c.In.CouponPromos ?? before.CouponPromos;
        if (promos && before.Kind != AccountKind.Gmail)          // the tab "Werbung" is Gmail's
        {
            var tab = new Validator(); tab.Fail("couponPromos", Validator.NotValid);
            return tab.Error!;
        }
        if (folder.Length > 0 && folder != before.CouponFolder && !await store.HasLabelAsync(c.UserId, before.Id, folder, c.Ct))
        {
            var bad = new Validator(); bad.Fail("couponFolder", Validator.NotValid);
            return bad.Error!;
        }
        if (name == before.Name && cleanup == before.Cleanup && folder == before.CouponFolder && promos == before.CouponPromos)
            return Error.Conflict("mailbox.unchanged", "The mailbox already has these settings.");
        var undo = Ids.New();
        await c.Tx.ExecAsync("insert into mail_option_undo (id, owner_id, account_id, name, cleanup, coupon_folder, coupon_promos) values ($1, $2, $3, $4, $5, $6, $7)", c.Ct, undo, c.UserId, before.Id, before.Name, before.Cleanup, before.CouponFolder, before.CouponPromos);
        await c.Tx.ExecAsync("update mail_account set name = $3, cleanup = $4, coupon_folder = $5, coupon_promos = $6 where owner_id = $1 and id = $2", c.Ct, c.UserId, before.Id, name, cleanup, folder, promos);
        await MailboxMenus.SetAsync(c.Tx, c.UserId, c.Ct);
        c.Changed("update", "mailbox", before.Id.ToString("D"), null, null);          // which mailbox, no values: nothing of a mailbox goes into the AI's history
        return new MailboxOptionsChange(undo, before.Address, name, cleanup, folder, promos);
    }
}

/// <summary>The undo of <c>set_mailbox_options</c>: puts back the values that call replaced. Works once; only the caller's own record, else "not found" (DATA-03).</summary>
[Tool]
public sealed class UndoMailboxOptions : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var row = (await c.Tx.QueryAsync("delete from mail_option_undo where owner_id = $1 and id = $2 returning account_id, name, cleanup, coupon_folder, coupon_promos",
            static r => (Account: r.GetGuid(0), Name: r.GetString(1), Cleanup: r.GetString(2), Folder: r.GetString(3), Promos: r.GetBoolean(4)), c.Ct, c.UserId, c.In)).FirstOrDefault();
        if (row.Name is null) return Error.NotFound("mailbox.nothing_to_undo", "There is no change of mailbox settings to take back.");
        if (await c.Tx.ExecAsync("update mail_account set name = $3, cleanup = $4, coupon_folder = $5, coupon_promos = $6 where owner_id = $1 and id = $2", c.Ct, c.UserId, row.Account, row.Name, row.Cleanup, row.Folder, row.Promos) == 0)
            return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        await MailboxMenus.SetAsync(c.Tx, c.UserId, c.Ct);
        c.Changed("undo", "mailbox", row.Account.ToString("D"), null, null);
        return new None();
    }
}

/// <param name="Account">The mailbox's address or id, as list_folders gives it.</param>
public sealed record MailboxPick(string Account)
{
    public Error? Check()
    {
        var v = new Validator();
        v.Text("account", Account, 200);
        return v.Error;
    }
}

/// <summary>What one press of "Trennen" would do, for the card of the approval.</summary>
public sealed record RemovePreview(string Action, string Name, string Address);

[NoTool("a preview is run by the tool door for the tool that names it, as part of its question")]
public sealed class PreviewRemoveMailbox(IServiceProvider services) : Service<MailboxPick, RemovePreview>
{
    public override ServiceInfo Info => new(Op.Read, Permissions.Session);

    protected override Error? Validate(MailboxPick input) => input.Check();

    protected override async ValueTask<Result<RemovePreview>> Run(Call<MailboxPick> c)
    {
        var found = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!found.Ok) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        var a = found.Value[0];
        return new RemovePreview("Disconnect this mailbox for good: its stored password, Mail's copy of its headers, waiting mail and the proposals of the AI are deleted. The mail at the provider stays.", a.Label, a.Address);
    }
}

/// <summary>
/// "Trennen": deletes the person's mailbox: the stored (sealed) app password and Mail's copy of its headers, its waiting mail and proposals go with it (foreign keys). The mails at Google stay. Another person's mailbox is "not found" (DATA-03).
/// Dangerous and never undone: the password cannot come back, and the AI cannot type a new one (it needs the person), so the tool door runs it only with the person's approval of exactly this mailbox.
/// </summary>
[Tool]
public sealed class RemoveMailbox(AccountStore store, IServiceProvider services, Mail.Reading.HtmlStore opened, Mail.Inbox.SearchStore searches) : Service<MailboxPick, None>
{
    public override ServiceInfo Info => new(Op.Write, Permissions.Session) { Danger = Danger.Dangerous, NoUndo = true, Preview = typeof(PreviewRemoveMailbox), GoesOut = false };

    protected override Error? Validate(MailboxPick input) => input.Check();

    protected override async ValueTask<Result<None>> Run(Call<MailboxPick> c)
    {
        var found = await MailAccess.AccountsAsync(services, c.UserId, c.In.Account, c.Ct);
        if (!found.Ok) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        if (!await store.DeleteAsync(c.UserId, found.Value[0].Id, c.Ct)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        opened.Forget(c.UserId, found.Value[0].Id);          // nothing of its opened mails stays in memory
        searches.Forget(c.UserId);
        MailboxMenus.Set(c.UserId, await store.ListAsync(c.UserId, c.Ct));
        c.Changed("delete", "mailbox", found.Value[0].Id.ToString("D"), null, null);
        return new None();
    }
}
