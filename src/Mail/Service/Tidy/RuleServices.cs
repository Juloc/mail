using Base.Core;
using Base.Data;
using Base.Service;

namespace Mail.Tidy;

// "Ab jetzt immer" (DECISIONS 65): the person's rules. Every statement names the owner.

/// <summary>What the rule services share.</summary>
internal static class Rules
{
    public static Error Gone => Error.NotFound("tidy.rule_not_found", "This rule is not there (anymore).");
    public static Error NoFolder => Error.NotFound("mail.no_such_folder", "No folder of yours has this name.");

    /// <summary>The folder a target names: one of the person's (by its name), or the default folder of the paid bills, which is made when first needed. Null: no such folder.</summary>
    public static async ValueTask<string?> FolderAsync(SqlTx tx, Guid owner, string target, string? folder, CancellationToken ct)
    {
        if (target != TargetKind.Folder) return "";
        var named = await tx.QueryAsync("select name from mail_sync where owner_id = $1 and role = 'label' and lower(name) = lower($2) limit 1", static r => r.GetString(0), ct, owner, folder!.Trim());
        if (named.Count > 0) return named[0];
        var standard = Groups.DefaultTarget(Groups.Bills).Folder!;
        return string.Equals(folder!.Trim(), standard, StringComparison.OrdinalIgnoreCase) ? standard : null;
    }

    public static string[] Addresses(IEnumerable<string> senders) => [.. senders.Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0).Distinct()];

    /// <summary>Gives senders to a sender rule; each leaves the sender rule it was in, and a rule that has none left goes.</summary>
    public static async ValueTask OwnAsync(SqlTx tx, Guid owner, Guid rule, string[] senders, DateTimeOffset now, CancellationToken ct)
    {
        await tx.ExecAsync("delete from mail_rule_sender where owner_id = $1 and own and sender = any($2) and rule_id <> $3", ct, owner, senders, rule);
        await tx.ExecAsync("insert into mail_rule_sender (rule_id, owner_id, sender, own, first_seen) select $1, $2, s, true, $4 from unnest($3::text[]) as s on conflict do nothing", ct, rule, owner, senders, now);
        await tx.ExecAsync("delete from mail_rule r where r.owner_id = $1 and r.grp is null and r.id <> $2 and not exists (select 1 from mail_rule_sender s where s.rule_id = r.id)", ct, owner, rule);
    }
}

/// <summary>The person's rules with their senders, what they did in the last seven days and last.</summary>
[Tool]
public sealed class ReadTidyRules(TimeProvider clock) : Service<None, RulesView>
{
    public const int MaxSenders = 500;

    public override ServiceInfo Info => new(Op.Read, "mail.read") { Transient = true, ForeignText = true };

    protected override async ValueTask<Result<RulesView>> Run(Call<None> c)
    {
        var now = clock.GetUtcNow();
        var batch = c.Sql.Batch();
        var rules = batch.Add("select id, grp, target, folder, created, looked from mail_rule where owner_id = $1 order by created, id",
            static r => (Id: r.GetGuid(0), Group: r.IsDBNull(1) ? null : r.GetString(1), Target: r.GetString(2), Folder: r.GetString(3), Created: r.GetFieldValue<DateTimeOffset>(4), Looked: r.GetFieldValue<DateTimeOffset>(5)), c.UserId);
        var senders = batch.Add($"""
            select rule_id, sender, excluded, own, first_seen from (
              select s.*, row_number() over (partition by s.rule_id order by s.first_seen desc, s.sender) as n from mail_rule_sender s where s.owner_id = $1) x
            where n <= {MaxSenders} order by rule_id, sender
            """, static r => (Rule: r.GetGuid(0), Sender: r.GetString(1), Out: r.GetBoolean(2), Own: r.GetBoolean(3), First: r.GetFieldValue<DateTimeOffset>(4)), c.UserId);
        var runs = batch.Add("""
            select r.rule_id, r.id, r.day, coalesce(sum(i.copies) filter (where i.state in ('moved', 'restored', 'lost')), 0)::int, r.updated, r.undo
            from mail_clean_run r join mail_clean_item i on i.run_id = r.id and i.owner_id = r.owner_id
            where r.owner_id = $1 and r.rule_id is not null and r.created > $2
            group by r.id order by r.updated desc
            """, static r => (Rule: r.GetGuid(0), Day: new RuleDay(r.GetGuid(1), DateOnly.FromDateTime(r.GetFieldValue<DateTime>(2)), r.GetInt32(3), r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetString(5))), c.UserId, now - CleanRound.Keep);
        await batch.RunAsync(c.Ct);
        var week = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-6);
        return new RulesView([.. rules.Items.Select(rule =>
        {
            var mine = runs.Items.Where(x => x.Rule == rule.Id).Select(x => x.Day).ToList();
            return new RuleView(rule.Id, rule.Group, new GroupTarget(rule.Target, rule.Folder.Length == 0 ? null : rule.Folder), rule.Created,
                [.. senders.Items.Where(s => s.Rule == rule.Id).Select(s => new RuleSender(s.Sender, s.Out, !s.Own && !s.Out && s.First > rule.Looked))],
                mine.FirstOrDefault(), [.. mine.Where(d => d.Day >= week).OrderByDescending(d => d.Day)], Groups.WaitDays(rule.Group));
        })]);
    }
}

/// <summary>"Ab jetzt immer" for a group (one rule a group: saving again changes its target) or for senders (a sender has one rule of its own, which wins over a group's).</summary>
[Tool]
public sealed class SaveTidyRule(TimeProvider clock) : Service<SaveRuleInput, RuleSaved>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, GoesOut = false };

    protected override Error? Validate(SaveRuleInput input) => input.Check();

    protected override async ValueTask<Result<RuleSaved>> Run(Call<SaveRuleInput> c)
    {
        var group = string.IsNullOrEmpty(c.In.Group) ? null : c.In.Group;
        var target = c.In.Target is { } chosen ? new GroupTarget(chosen, c.In.Folder)
            : group is null ? new GroupTarget(TargetKind.Archive, null)
            : (await c.Tx.QueryAsync("select target, folder from mail_group_target where owner_id = $1 and grp = $2", static r => new GroupTarget(r.GetString(0), r.GetString(1)), c.Ct, c.UserId, group)).FirstOrDefault() ?? Groups.DefaultTarget(group);
        if (await Rules.FolderAsync(c.Tx, c.UserId, target.Target, target.Folder, c.Ct) is not { } folder) return Rules.NoFolder;
        var now = clock.GetUtcNow();
        var id = Ids.New();
        if (group is null)
        {
            await c.Tx.ExecAsync("insert into mail_rule (id, owner_id, target, folder, created, looked) values ($1, $2, $3, $4, $5, $5)", c.Ct, id, c.UserId, target.Target, folder, now);
            await Rules.OwnAsync(c.Tx, c.UserId, id, Rules.Addresses(c.In.Senders!), now, c.Ct);
            return new RuleSaved(id);
        }
        var kept = (await c.Tx.QueryAsync("""
            insert into mail_rule (id, owner_id, grp, target, folder, created, looked) values ($1, $2, $3, $4, $5, $6, $6)
            on conflict (owner_id, grp) where grp is not null do update set target = excluded.target, folder = excluded.folder
            returning id
            """, static r => r.GetGuid(0), c.Ct, id, c.UserId, group, target.Target, folder, now))[0];
        // who is in the group today is not "new" later
        if (kept == id)
            await c.Tx.ExecAsync(GroupSql.With + """
                insert into mail_rule_sender (rule_id, owner_id, sender, own, first_seen)
                select distinct $3::uuid, $1::uuid, i.sender, false, $4::timestamptz from item i where i.grp = $5
                on conflict do nothing
                """, c.Ct, c.UserId, GroupSql.AnyAge(clock), id, now, group);
        return new RuleSaved(kept);
    }
}

/// <summary>Changes where a rule moves mail from now on.</summary>
public sealed class SetTidyRuleTarget : Service<RuleTargetInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(RuleTargetInput input)
    {
        var v = new Validator();
        v.OneOf("target", input.Target, TargetKind.All);
        v.Text("folder", input.Folder, 200, min: input.Target == TargetKind.Folder ? 1 : 0);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<RuleTargetInput> c)
    {
        if (await Rules.FolderAsync(c.Tx, c.UserId, c.In.Target, c.In.Folder, c.Ct) is not { } folder) return Rules.NoFolder;
        return await c.Tx.ExecAsync("update mail_rule set target = $3, folder = $4 where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In.Id, c.In.Target, folder) == 0 ? Rules.Gone : new None();
    }
}

/// <summary>Deletes a rule. What it moved stays where it is and can still be taken back.</summary>
[Tool]
public sealed class DeleteTidyRule : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write") { Danger = Danger.Dangerous, GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync("delete from mail_rule where owner_id = $1 and id = $2", c.Ct, c.UserId, c.In) == 0 ? Rules.Gone : new None();
}

/// <summary>Takes a sender out of a rule, or puts it back (into).</summary>
public sealed class SetTidyRuleSender(TimeProvider clock) : Service<RuleSenderInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override Error? Validate(RuleSenderInput input)
    {
        var v = new Validator();
        v.Text("sender", input.Sender, 320);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<RuleSenderInput> c)
    {
        var sender = c.In.Sender.Trim().ToLowerInvariant();
        var rules = await c.Tx.QueryAsync("select grp from mail_rule where owner_id = $1 and id = $2", static r => r.IsDBNull(0) ? "" : r.GetString(0), c.Ct, c.UserId, c.In.Id);
        if (rules.Count == 0) return Rules.Gone;
        var now = clock.GetUtcNow();
        if (rules[0].Length > 0)
            await c.Tx.ExecAsync("""
                insert into mail_rule_sender (rule_id, owner_id, sender, own, excluded, first_seen) values ($1, $2, $3, false, $4, $5)
                on conflict (rule_id, sender) do update set excluded = excluded.excluded
                """, c.Ct, c.In.Id, c.UserId, sender, c.In.Out, now);
        else if (!c.In.Out) await Rules.OwnAsync(c.Tx, c.UserId, c.In.Id, [sender], now, c.Ct);
        else
        {
            await c.Tx.ExecAsync("delete from mail_rule_sender where owner_id = $1 and rule_id = $2 and sender = $3", c.Ct, c.UserId, c.In.Id, sender);
            await c.Tx.ExecAsync("delete from mail_rule r where r.owner_id = $1 and r.id = $2 and not exists (select 1 from mail_rule_sender s where s.rule_id = r.id)", c.Ct, c.UserId, c.In.Id);
        }
        return new None();
    }
}

/// <summary>The person has seen the rules' new senders.</summary>
public sealed class SeenTidyRules(TimeProvider clock) : Service<None, None>
{
    public override ServiceInfo Info => new(Op.Write, "mail.write");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        await c.Tx.ExecAsync("update mail_rule set looked = $2 where owner_id = $1", c.Ct, c.UserId, clock.GetUtcNow());
        return new None();
    }
}
