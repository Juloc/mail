using Base.Core;
using Base.Data;
using Base.Service;

namespace Mail.Tidy;

/// <summary>Where the mails of a group go: the archive, the trash, or a folder the person has (by its name, in any of the accounts), or the default folder of the paid bills, which is made when first needed.</summary>
public sealed class SetTidyTarget : Service<SetTargetInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(SetTargetInput input)
    {
        var v = new Validator();
        v.OneOf("group", input.Group, Groups.All);
        v.OneOf("target", input.Target, TargetKind.All);
        v.Text("folder", input.Folder, 200, min: input.Target == TargetKind.Folder ? 1 : 0);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<SetTargetInput> c)
    {
        if (await Rules.FolderAsync(c.Tx, c.UserId, c.In.Target, c.In.Folder, c.Ct) is not { } folder) return Rules.NoFolder;
        await c.Tx.ExecAsync("""
            insert into mail_group_target (owner_id, grp, target, folder) values ($1, $2, $3, $4)
            on conflict (owner_id, grp) do update set target = excluded.target, folder = excluded.folder
            """, c.Ct, c.UserId, c.In.Group, c.In.Target, folder);
        return new None();
    }
}

/// <summary>
/// "Not this one": remembers that a sender (every mail of it) or one mail does not belong in a group, so it is never proposed there again. Saying it twice is the same "no". <c>take_back</c> is the person's (<see cref="TakeBackTidyRefusal"/>).
/// A tool: it only hides from a proposal.
/// </summary>
[Tool]
public sealed class RefuseTidy(TimeProvider clock) : Service<RefusalInput, Refusal>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { GoesOut = false };

    protected override Error? Validate(RefusalInput input)
    {
        var v = new Validator();
        v.OneOf("group", input.Group, Groups.All);
        v.OptionalText("sender", input.Sender, 320);
        v.OptionalText("id", input.Id, 64);
        var mail = input.Account is not null && !string.IsNullOrWhiteSpace(input.Id);
        if (mail == !string.IsNullOrWhiteSpace(input.Sender) || (input.Account is not null) != !string.IsNullOrWhiteSpace(input.Id)) v.Fail("sender", "invalid");          // a sender, or a mail of an account
        return v.Error;
    }

    protected override async ValueTask<Result<Refusal>> Run(Call<RefusalInput> c)
    {
        var sender = (c.In.Sender ?? "").Trim().ToLowerInvariant();
        var id = (c.In.Id ?? "").Trim();
        if (c.In.Account is { } account && (await c.Tx.QueryAsync("select 1 from mail_account where owner_id = $1 and id = $2", static r => r.GetInt32(0), c.Ct, c.UserId, account)).Count == 0)
            return Error.NotFound("mail.account_not_found", "This account does not exist.");
        await c.Tx.ExecAsync("""
            insert into mail_sort_no (id, owner_id, grp, sender, account_id, gmail_id, made) values ($1, $2, $3, $4, $5, $6, $7)
            on conflict do nothing
            """, c.Ct, Ids.New(), c.UserId, c.In.Group, sender, c.In.Account, id, clock.GetUtcNow());
        var kept = await c.Tx.QueryAsync("select id from mail_sort_no where owner_id = $1 and grp = $2 and sender = $3 and gmail_id = $4 and account_id is not distinct from $5",
            static r => r.GetGuid(0), c.Ct, c.UserId, c.In.Group, sender, id, c.In.Account);
        return new Refusal(kept[0]);
    }
}

/// <summary>Takes a "no" back: the sender or mail may be proposed again. Only the caller's own; any other id is "not found" (DATA-03).</summary>
public sealed class TakeBackTidyRefusal : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync("delete from mail_sort_no where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In) == 0
            ? Error.NotFound("tidy.refusal_not_found", "This is not remembered (anymore).")
            : new None();
}

/// <summary>Whether the person has said "no" to this mail, or to its sender, in the group: what the two keys under an opened mail say.</summary>
public sealed class ReadTidyKept : Service<KeptQuery, KeptState>
{
    public override ServiceInfo Info => new(Op.Read, "mail.read");

    protected override Error? Validate(KeptQuery input) => GroupQuery.Check(input.Group);

    protected override async ValueTask<Result<KeptState>> Run(Call<KeptQuery> c) => (await c.Sql.QueryAsync("""
        select exists (select 1 from mail_sort_no n where n.owner_id = $1 and n.grp = $2 and n.account_id = $3 and n.gmail_id = $4),
               exists (select 1 from mail_sort_no n join mail_header h on h.owner_id = n.owner_id and h.sender = n.sender
                       where n.owner_id = $1 and n.grp = $2 and n.sender <> '' and h.account_id = $3 and h.gmail_id = $4)
        """, static r => new KeptState(r.GetBoolean(0), r.GetBoolean(1)), c.Ct, c.UserId, c.In.Group, c.In.Account, c.In.Id))[0];
}
