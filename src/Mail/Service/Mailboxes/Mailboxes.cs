using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Npgsql;

namespace Mail.Mailboxes;

/// <summary>What the form of a mailbox sends. The app password is in it: it is never written by <see cref="ToString"/>, never logged and never part of an answer.</summary>
public sealed record MailboxInput(Guid? Id, string Name, string Address, string Password, string Cleanup = Mail.Data.Mailbox.Cleanup.Off, string CouponFolder = "", bool CouponPromos = false)
{
    public override string ToString() => "MailboxInput";

    /// <summary>The input as it is used: texts trimmed; the app password without the spaces Google shows it with ("abcd efgh ijkl mnop").</summary>
    internal MailboxInput Clean() => this with { CouponFolder = (CouponFolder ?? "").Trim(), Name = (Name ?? "").Trim(), Address = (Address ?? "").Trim(), Password = new string((Password ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()) };

    internal static Validator Check(MailboxInput raw, bool passwordNeeded)
    {
        var v = new Validator();
        var i = raw.Clean();
        v.Text("name", i.Name, 40);
        v.OneOf("cleanup", i.Cleanup, Mail.Data.Mailbox.Cleanup.All);
        if ((i.CouponFolder ?? "").Length > 200) v.Fail("coupon_folder", Validator.TooLong);
        var address = v.Text("address", i.Address, 254);
        if (address.Length > 0 && (address.Count(ch => ch == '@') != 1 || address.StartsWith('@') || address.EndsWith('@') || address.Any(char.IsWhiteSpace) || !address[(address.IndexOf('@') + 1)..].Contains('.')))
            v.Fail("address", Validator.NotValid);
        if (i.Password.Length == 0) { if (passwordNeeded) v.Fail("password", Validator.Required); }
        else if (i.Password.Length > 100) v.Fail("password", Validator.TooLong);
        return v;
    }
}

/// <summary>The unread count of a mailbox that "Prüfen" found.</summary>
public sealed record MailboxCheck(int Unread);

/// <summary>The person's connected mailboxes for the settings (only their own: DATA-03). Never a password, not even sealed.</summary>
[NoTool("the settings list of the person's own mailboxes; the AI reads its accounts through the tools")]
public sealed class ListMailboxes : Service<None, IReadOnlyList<MailAccount>>
{
    public override ServiceInfo Info => new(Op.Read, Permissions.Session);

    protected override async ValueTask<Result<IReadOnlyList<MailAccount>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync($"select {AccountStore.ListColumns} from mail_account where owner_id = $1 order by lower(name), lower(address), id", AccountStore.ReadListed, c.Ct, c.UserId);
}

/// <summary>One mailbox of the person for the dialog; another person's is "not found" (DATA-03).</summary>
[NoTool("the settings dialog of the person's own mailbox")]
public sealed class ReadMailbox : Service<Guid, MailAccount>
{
    public override ServiceInfo Info => new(Op.Read, Permissions.Session);

    protected override async ValueTask<Result<MailAccount>> Run(Call<Guid> c)
    {
        // with the mails of the outbox that would go with the mailbox (the question before "Entfernen" names them)
        var rows = await c.Sql.QueryAsync($"select {AccountStore.Columns}, (select count(*)::int from mail_outbox o where o.owner_id = mail_account.owner_id and o.account_id = mail_account.id) from mail_account where owner_id = $1 and id = $2",
            static r => AccountStore.Read(r) with { Unsent = r.GetInt32(12) }, c.Ct, c.UserId, c.In);
        if (rows.Count != 1) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        // the labels the coupon source may be (S3): the account's label folders of the cache, only this person's (DATA-01)
        var labels = await c.Sql.QueryAsync("select folder_id, name from mail_sync where owner_id = $1 and account_id = $2 and role = 'label' order by lower(name), folder_id", static r => new MailLabel(r.GetString(0), r.GetString(1)), c.Ct, c.UserId, c.In);
        return rows[0] with { Labels = labels };
    }
}

/// <summary>
/// Connects a Gmail mailbox or changes one: the name, the address and the app password the person types (the servers are fixed, <see cref="Gmail"/>). The mailbox is opened first and saved only when that works, so a typo is caught;
/// the password is sealed at once (<see cref="AccountStore"/>) and an empty password on an edit keeps the old one. Saving hands out what reaches beyond the app: a password for the person's whole Google mail, so it declares the
/// step-up (AUTH-15) and the button of the form is the confirmation (<c>Form.Confirms</c>, decision 465). Never a tool (TOOL-04): the AI must not be able to connect a mailbox.
/// </summary>
[NoTool("it takes an app password: a secret that reaches beyond the app (TOOL-04)")]
public sealed class SaveMailbox(AccountStore store, MailboxChecker checker, TimeProvider clock, Mail.Reading.HtmlStore opened) : Service<MailboxInput, MailAccount>
{
    public const string Purpose = "mailbox.save";

    public override ServiceInfo Info => new(Op.Execute, Permissions.Session) { StepUp = Purpose, Secret = true };

    protected override Error? Validate(MailboxInput input) => MailboxInput.Check(input, passwordNeeded: input.Id is null).Error;

    protected override async ValueTask<Result<MailAccount>> Run(Call<MailboxInput> c)
    {
        var i = c.In.Clean();
        if (i.Id is { } id && await store.GetAsync(c.UserId, id, c.Ct) is null) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        // the coupon source must be one of the account's own labels (or none); a new mailbox has no labels yet
        if (i.CouponFolder.Length > 0 && (i.Id is not { } own || !await store.HasLabelAsync(c.UserId, own, i.CouponFolder, c.Ct)))
        {
            var bad = new Validator(); bad.Fail("coupon_folder", Validator.NotValid);
            return bad.Error!;
        }
        // Gmail is asked only when what it checks changed: a new mailbox, another address or a new password. A change of the name or of the AI's settings saves at once
        // (asking Gmail lists every folder and took over a minute for a large mailbox, so a save looked hung) and keeps the time of the last check.
        var stored = i.Id is { } sid ? await store.GetAsync(c.UserId, sid, c.Ct) : null;
        var unchanged = stored is not null && i.Password.Length == 0 && string.Equals(stored.Address, i.Address, StringComparison.OrdinalIgnoreCase);
        if (!unchanged)
        {
            var checkedMailbox = await checker.CheckAsync(c.UserId, i.Id, i.Address, i.Password, c.Ct);
            if (!checkedMailbox.Ok) return checkedMailbox.Error!;
        }
        var details = Gmail.Details(i.Name, i.Address, i.Cleanup, i.CouponFolder, i.CouponPromos);
        var now = clock.GetUtcNow();
        try
        {
            MailAccount saved;
            if (i.Id is { } known)
            {
                if (!await store.UpdateAsync(c.UserId, known, details, i.Password.Length == 0 ? null : i.Password, unchanged ? stored!.CheckedAt : now, c.Ct)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
                saved = (await store.GetAsync(c.UserId, known, c.Ct))!;
                if (!unchanged) opened.Forget(c.UserId, known);          // another address is another mailbox: nothing of the old one stays in memory
            }
            else saved = await store.AddAsync(c.UserId, details, i.Password, now, c.Ct);
            Mail.Tidy.TidyMenu.Set(c.UserId, (await store.ListAsync(c.UserId, c.Ct)).Any(a => a.Cleanup != Cleanup.Off));       // the menu shows "Aufräumen" at once
            Mail.Coupons.CouponMenu.Set(c.UserId, (await store.ListAsync(c.UserId, c.Ct)).Any(a => a.CouponFolder.Length > 0 || a.CouponPromos));       // and "Gutscheine"
            return saved;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new Error(ErrorKind.Invalid, "invalid", "This address is already connected.", new Dictionary<string, string> { ["address"] = "mailbox.duplicate" });
        }
    }
}

/// <summary>
/// "Prüfen": opens the mailbox read-only and counts the unread mails of the inbox; for a saved mailbox it sets the time it was last checked. A typed password is tried as typed, an empty one uses the stored one. Nothing is
/// saved otherwise; the proof of the step-up is not needed because nothing leaves the app that Google does not already hold.
/// </summary>
[NoTool("it opens a mailbox with a password the person types or has stored")]
public sealed class CheckMailbox(AccountStore store, MailboxChecker checker, TimeProvider clock) : Service<MailboxInput, MailboxCheck>
{
    public override ServiceInfo Info => new(Op.Execute, Permissions.Session) { Secret = true };

    protected override Error? Validate(MailboxInput input) => MailboxInput.Check(input, passwordNeeded: false).Error;

    protected override async ValueTask<Result<MailboxCheck>> Run(Call<MailboxInput> c)
    {
        var i = c.In.Clean();
        if (i.Id is { } id && await store.GetAsync(c.UserId, id, c.Ct) is null) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        var result = await checker.CheckAsync(c.UserId, i.Id, i.Address, i.Password, c.Ct);
        if (!result.Ok) return result.Error!;
        // a saved mailbox that was checked as it is saved (its address unchanged) carries the time; a typed password that works is not saved by "Prüfen"
        if (i.Id is { } known && await store.GetAsync(c.UserId, known, c.Ct) is { } stored && string.Equals(stored.Address, i.Address, StringComparison.OrdinalIgnoreCase) && i.Password.Length == 0)
            await store.UpdateAsync(c.UserId, known, Gmail.Details(stored.Name, stored.Address, stored.Cleanup, stored.CouponFolder, stored.CouponPromos), null, clock.GetUtcNow(), c.Ct);
        return new MailboxCheck(result.Value);
    }
}

/// <summary>"Trennen": deletes the person's mailbox; the copy of its headers, waiting mail and proposals go with it (foreign keys). The mails at Google stay. Another person's mailbox is "not found".</summary>
[NoTool("disconnecting a mailbox is the person's own step")]
public sealed class RemoveMailbox(AccountStore store, Mail.Reading.HtmlStore opened) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, Permissions.Session);

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (!await store.DeleteAsync(c.UserId, c.In, c.Ct)) return Error.NotFound("mailbox.not_found", "This mailbox is not there (anymore).");
        opened.Forget(c.UserId, c.In);
        return Forget(c.UserId, await store.ListAsync(c.UserId, c.Ct));
    }

    private static None Forget(Guid owner, IReadOnlyList<MailAccount> left)
    {
        Mail.Tidy.TidyMenu.Set(owner, left.Any(a => a.Cleanup != Cleanup.Off));
        Mail.Coupons.CouponMenu.Set(owner, left.Any(a => a.CouponFolder.Length > 0 || a.CouponPromos));
        return new None();
    }
}
