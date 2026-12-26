using Base.Data;
using Base.Web;
using Mail.Sync;
using Npgsql;

namespace Mail.Tidy;

/// <summary>
/// One run of the look-through (DECISIONS 64): read the heads, mark the mailing lists, apply the rules, then ask the AI about the sorts nobody judged and about those the header alone made newsletters (a shop's parcel notice is none), <see cref="GroupAnswer.PerCall"/> at a time, the sorts with the most
/// mails first and those with fewer than <see cref="Small"/> mails last.
/// Its state is one row (<c>mail_look</c>); a run goes on only while that row is running and still names it, so a stop or a new start ends it between two steps. Every step does what is missing only, so a run that was cut off by a
/// restart is run again and goes on. The AI is asked through <see cref="ITidyAi"/>, which gives it no tools; logs hold numbers and codes only.
/// </summary>
public sealed class LookRound(NpgsqlDataSource db, LookSteps steps, ITidyAi ai, TimeProvider clock, ILogger<LookRound> log)
{
    /// <summary>
    /// Calls of one look-through, and of one day: 10 calls of 100 are 1,000 sorts, so one look reaches nearly everything of a large mailbox (the owner: "goes over everything once"). It is half of the 20 AI calls base gives a
    /// person a day, so the hourly sorting (8) and the coupons (4) keep room in practice.
    /// </summary>
    public const int CallsPerRun = 10, CallsPerDay = 10, MaxTokens = 4000;

    /// <summary>A sort with fewer mails than this is asked after all others.</summary>
    public const int Small = 3;

    private sealed record Sort(Guid Account, string Sender, string Pattern, bool Newsletter, int Mails, List<Guid> Newest);

    public async Task RunAsync(Guid owner, Guid run, CancellationToken ct)
    {
        Task<bool> GoOn() => IsCurrentAsync(owner, run, ct);
        if (!await StepAsync(owner, run, LookStep.Reading, ct)) return;
        while (await steps.ReadBatchAsync(owner, ct))
            if (!await GoOn()) return;
        if (!await StepAsync(owner, run, LookStep.Marks, ct)) return;
        await steps.MarkAsync(owner, GoOn, ct);
        if (!await StepAsync(owner, run, LookStep.Rules, ct)) return;
        await steps.ApplyRulesAsync(owner, ct);
        if (!await StepAsync(owner, run, LookStep.Ai, ct)) return;
        await AskAsync(owner, run, ct);
    }

    private async Task AskAsync(Guid owner, Guid run, CancellationToken ct)
    {
        // newest first within a sort, so the first words are those of the newest mail
        var mails = await db.QueryAsync(GroupSql.With + "select account_id, sender, pattern, row_id, grp is not null from item where grp is null or (grp = '" + Groups.Newsletters + "' and judged_by = '" + JudgedBy.Rule + "') order by at desc, gmail_id",
            static r => (Account: r.GetGuid(0), Sender: r.GetString(1), Pattern: r.GetString(2), Row: Guid.Parse(r.GetString(3)), Newsletter: r.GetBoolean(4)), ct, owner, GroupSql.Cutoff(clock));
        var sorts = mails.GroupBy(m => (m.Account, m.Sender, m.Pattern))
            .Select(g => new Sort(g.Key.Account, g.Key.Sender, g.Key.Pattern, g.First().Newsletter, g.Count(), [.. g.Select(m => m.Row).Take(20)]))
            .OrderBy(s => s.Mails < Small).ThenByDescending(s => s.Mails).ThenBy(s => s.Sender, StringComparer.Ordinal).ThenBy(s => s.Pattern, StringComparer.Ordinal).ToList();

        var (calls, done) = (await db.QueryAsync("select calls, done from mail_look where owner_id = $1 and run_id = $2", static r => (r.GetInt32(0), r.GetInt32(1)), ct, owner, run)).FirstOrDefault();
        var today = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var usedToday = (await db.QueryAsync("select count(*)::int from mail_look_call where owner_id = $1 and made >= $2", static r => r.GetInt32(0), ct, owner, today))[0];
        var allowed = Math.Max(0, Math.Min(CallsPerRun - calls, CallsPerDay - usedToday));
        var total = done + Math.Min(sorts.Count, allowed * GroupAnswer.PerCall);
        await db.ExecAsync("update mail_look set total = $3, left_over = $4, updated = $5 where owner_id = $1 and run_id = $2 and state = 'running'", ct, owner, run, total, sorts.Count, clock.GetUtcNow());

        // Mail's own calls a day are used up: nothing is asked, and the page says so
        var error = allowed == 0 && sorts.Count > 0 && usedToday >= CallsPerDay ? AiCodes.Limit : null;
        var asked = 0;
        foreach (var batch in sorts.Chunk(GroupAnswer.PerCall).Take(allowed))
        {
            if (!await IsCurrentAsync(owner, run, ct)) return;
            var heads = (await db.QueryAsync("select row_id, from_text, subject, snippet from mail_header where owner_id = $1 and row_id = any($2)",
                static r => (Row: r.GetGuid(0), From: r.GetString(1), Subject: r.GetString(2), Snippet: r.GetString(3)), ct, owner, batch.SelectMany(s => s.Newest).ToArray()))
                .GroupBy(h => h.Row).ToDictionary(g => g.Key, g => g.First());
            var question = new List<(Sort Sort, AskedSort Asked)>();
            foreach (var sort in batch)
            {
                var of = sort.Newest.Where(heads.ContainsKey).Select(r => heads[r]).ToList();
                if (of.Count == 0) continue;          // gone since the list was made
                question.Add((sort, new AskedSort(question.Count + 1, of[0].From, [.. of.Select(h => h.Subject).Distinct().Take(GroupAnswer.Subjects)], of[0].Snippet)));
            }
            if (question.Count == 0) continue;

            var text = GroupAnswer.Text([.. question.Select(q => q.Asked)]);
            while (text.Length > GroupAnswer.MostText && question.Count > 1)          // what does not fit waits for the next look
            {
                question.RemoveRange(question.Count / 2, question.Count - question.Count / 2);
                text = GroupAnswer.Text([.. question.Select(q => q.Asked)]);
            }
            var answer = await ai.AskAsync(owner, GroupAnswer.Prompt, text, MaxTokens, ct);
            var reached = answer.Ok || answer.Error!.Code is not (AiCodes.Off or AiCodes.Limit);
            if (reached)
            {
                await db.ExecAsync("insert into mail_look_call (owner_id, made) values ($1, $2)", ct, owner, clock.GetUtcNow());
                await db.ExecAsync("update mail_look set calls = calls + 1, updated = $3 where owner_id = $1 and run_id = $2", ct, owner, run, clock.GetUtcNow());
            }
            if (!answer.Ok) { error = answer.Error!.Code; break; }
            var groups = GroupAnswer.Parse(answer.Value, question.Count);
            // nothing that counts: a sort without a judgment is "nothing", a newsletter by the header stays one and is asked again another time
            await steps.StoreAsync(owner, [.. question.Select((q, i) => (q.Sort.Account, q.Sort.Sender, q.Sort.Pattern, Group: groups[i] ?? (q.Sort.Newsletter ? null : Groups.Nothing))).Where(s => s.Group is not null).Select(s => (s.Account, s.Sender, s.Pattern, s.Group!))], JudgedBy.Ai, ct);
            var judged = question.Count;
            asked += judged;
            await db.ExecAsync("update mail_look set done = done + $3, left_over = $4, updated = $5 where owner_id = $1 and run_id = $2", ct, owner, run, judged, sorts.Count - asked, clock.GetUtcNow());
        }
        await db.ExecAsync("update mail_look set state = 'done', left_over = $3, error = $4, updated = $5, finished = $5 where owner_id = $1 and run_id = $2 and state = 'running'",
            ct, owner, run, sorts.Count - asked, error, clock.GetUtcNow());
        log.LogInformation("Look-through: {Asked} sorts asked, {Left} left, code {Code}.", asked, sorts.Count - asked, error ?? "none");
    }

    private async Task<bool> IsCurrentAsync(Guid owner, Guid run, CancellationToken ct) =>
        (await db.QueryAsync("select 1 from mail_look where owner_id = $1 and run_id = $2 and state = 'running'", static r => r.GetInt32(0), ct, owner, run)).Count == 1;

    private async Task<bool> StepAsync(Guid owner, Guid run, string step, CancellationToken ct) =>
        await db.ExecAsync("update mail_look set step = $3, updated = $4 where owner_id = $1 and run_id = $2 and state = 'running'", ct, owner, run, step, clock.GetUtcNow()) == 1;

    /// <summary>The run gave up for good (the job failed on its last try).</summary>
    public Task FailAsync(Guid owner, Guid run, CancellationToken ct) =>
        db.ExecAsync("update mail_look set state = 'failed', error = 'mail.look_failed', updated = $3, finished = $3 where owner_id = $1 and run_id = $2 and state = 'running'", ct, owner, run, clock.GetUtcNow());
}
