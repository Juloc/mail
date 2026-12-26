using System.Diagnostics;
using Base.Core;
using Base.Data;
using Mail.Tidy;

namespace Mail.Tests.Tidy;

/// <summary>Tests that measure time run alone, after the others, so the number is the statement's and not the load of the test run.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeasuredCollection
{
    public const string Name = "measured";
}

/// <summary>Reading the groups of a mailbox of the owner's size (38,563 mails) takes under 300 ms.</summary>
[Collection(MeasuredCollection.Name)]
public sealed class GroupSpeedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_groups_of_38563_mails_are_read_in_under_300_ms()
    {
        await using var k = await GroupKit.StartAsync();
        // 36,000 in the inbox and labels of 600 senders with 5 subjects each, 2,563 sent to 300 addresses; a fifth of the senders have a mailing list mark
        await k.Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, size, arrived, to_text, unsub)
            select $1, $2, case when i <= 2563 then $3 when i % 4 = 0 then 'Familie' else 'INBOX' end, i, 'm' || i, 't' || i,
                   case when i <= 2563 then 'me@example.com' else 'Sender ' || (i % 600) || ' <s' || (i % 600) || '@example.com>' end,
                   (array['News of the week', 'Your order has shipped', 'A reminder', 'Please rate us', 'Hello'])[1 + i % 5] || ' ' || i,
                   now() - make_interval(hours => i % 20000), 'made-up first words of a mail', i % 3 = 0, i % 97 = 0, 1000, now() - make_interval(hours => i % 20000),
                   case when i <= 2563 then 'x' || (i % 300) || '@example.com' else '' end, i % 600 < 120
            from generate_series(1, 38563) as i
            """, Ct, k.Owner, k.Account, GroupKit.Sent);
        k.Ai.Choose = subject => subject.StartsWith("Your order", StringComparison.Ordinal) ? Groups.Parcels : "";          // the header newsletters stay newsletters
        var watch = Stopwatch.StartNew();
        var look = await k.LookAsync();
        Assert.InRange(look.Done, 500, 700);
        Assert.Equal((LookState.Done, look.Done, 0), (look.State, look.Done, look.Left));
        TestContext.Current.TestOutputHelper!.WriteLine($"look-through of 38,563 mails (fake mailbox and AI): {watch.Elapsed.TotalSeconds:0.00} s");
        await k.Data.Write.ExecAsync("analyze mail_header", Ct);
        await k.Data.Write.ExecAsync("analyze mail_sort", Ct);

        var best = TimeSpan.MaxValue;
        GroupsView view = null!;
        for (var i = 0; i < 3; i++)
        {
            watch.Restart();
            view = await k.GroupsAsync();
            if (watch.Elapsed < best) best = watch.Elapsed;
        }
        TestContext.Current.TestOutputHelper!.WriteLine($"groups: {best.TotalMilliseconds:0} ms, {string.Join(", ", view.Groups.Select(g => g.Group + " " + g.Count))}");
        Assert.True(view.Groups.Sum(g => g.Count) > 1000);
        // the largest group: its senders and a late page of its mails
        var largest = view.Groups.MaxBy(g => g.Count)!.Group;
        var senders = await BestAsync(() => k.CallAsync<ReadTidySenders, GroupQuery, SendersView>(new GroupQuery(largest)));
        var mails = await BestAsync(() => k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(new GroupMailQuery(largest, Page: 40)));
        var beyond = await BestAsync(() => k.CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(new GroupMailQuery(largest, Page: 9000)));
        TestContext.Current.TestOutputHelper!.WriteLine($"senders: {senders.TotalMilliseconds:0} ms, mails: {mails.TotalMilliseconds:0} ms, a page behind the end: {beyond.TotalMilliseconds:0} ms");
        Assert.True(senders < TimeSpan.FromMilliseconds(300), $"reading the senders took {senders.TotalMilliseconds:0} ms");
        Assert.True(mails < TimeSpan.FromMilliseconds(300), $"reading a page of mails took {mails.TotalMilliseconds:0} ms");
        Assert.True(best < TimeSpan.FromMilliseconds(300), $"reading the groups took {best.TotalMilliseconds:0} ms");
    }

    private static async Task<TimeSpan> BestAsync(Func<Task> read)
    {
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            await read();
            if (watch.Elapsed < best) best = watch.Elapsed;
        }
        return best;
    }
}
