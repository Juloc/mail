using System.Diagnostics;
using System.Text;
using Base.Service;
using Base.Ui;
using Base.Web.Files;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>Tests that measure the whole process: they run alone.</summary>
[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;

/// <summary>Many frames with pictures, many of them left: afterwards every place is free, nothing runs and nothing is held.</summary>
[Collection(nameof(Alone))]
public sealed class PictureLoadTests
{
    private static async Task<(ReadingKit Kit, Reader Who, List<string> Mails)> StartAsync(int mails)
    {
        var kit = await ReadingKit.StartAsync();
        var a = await kit.PersonAsync("Anna Load");
        var added = new List<MailHeader>();
        for (var i = 0; i < mails; i++)
        {
            var mail = a.Server.InThread("r" + i, "INBOX", "Ben <ben@example.com>", "Offer", "x");
            a.Server.Body(mail, null, i % 5 == 4 ? "<table><tr><td>none</td></tr></table>" : $"<table><tr><td><img src=\"https://img.example.net/{i}.png\"></td></tr></table>");
            added.Add(mail);
        }
        await kit.SyncAsync(a);
        return (kit, a, [.. added.Select(m => m.GmailId)]);
    }

    /// <summary>
    /// What the frame's request does, with the request's token: the service, then the answer written. Not through the test server: a request that is left there keeps its database connection (a real server gives it back), and
    /// this test is about the places of the pictures.
    /// </summary>
    private static async Task<string?> OpenAsync(ReadingKit kit, Reader who, string mailId, TimeSpan? leaveAfter)
    {
        using var leave = new CancellationTokenSource();
        if (leaveAfter is { } after) leave.CancelAfter(after);
        try
        {
            await using var scope = kit.Kit.App.Services.CreateAsyncScope();
            var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
            await request.ResolveCallerAsync(who.Token, CancellationToken.None);
            var result = await request.Run(ActivatorUtilities.CreateInstance<ReadMailHtml>(scope.ServiceProvider), new MailHtmlQuery(who.Account, mailId, Pictures: true), leave.Token);
            if (!result.Ok) return leaveAfter is null ? throw new InvalidOperationException(result.Error!.Code) : null;
            var mail = result.Value!;
            var plain = mail.Own is { } own ? LockedHtml.Answer(own.Html, own.Mark, own.Pictures) : LockedHtml.Answer(mail.Html, allowOutsideImages: false);
            IFileAnswer answer = mail.Pictures is not { } with ? plain
                : new SentMail(LockedHtml.Answer(with.Html, with.Mark, with.Pictures), plain, scope.ServiceProvider.GetRequiredService<PictureBuilds>());
            var context = new DefaultHttpContext { RequestAborted = leave.Token };
            using var body = new MemoryStream();
            context.Response.Body = body;
            await answer.ExecuteAsync(context);
            return Encoding.UTF8.GetString(body.ToArray());
        }
        catch (Exception) when (leave.IsCancellationRequested) { return null; /* left, as a person does */ }
    }

    private static async Task AllPlacesFreeAsync(ReadingKit kit)
    {
        var builds = kit.Kit.App.Services.GetRequiredService<PictureBuilds>();
        var held = new List<IDisposable?>();
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var i = 0; i < PictureBuilds.AtOnce; i++) held.Add(await builds.EnterAsync(soon.Token));
        for (var i = 0; i < PictureBuilds.SentAtOnce; i++) held.Add(builds.TrySend());
        Assert.Equal(0, held.Count(p => p is null));
        foreach (var place in held) place?.Dispose();
    }

    [Fact]
    public async Task Ten_frames_left_fifty_times_leave_both_places_free()
    {
        var (kit, a, frames) = await StartAsync(10);
        await using var _ = kit;
        var store = kit.Kit.App.Services.GetRequiredService<PictureStore>();
        kit.Pictures.Slow = TimeSpan.FromMilliseconds(30);

        for (var round = 0; round < 50; round++)
        {
            store.Forget(a.Account);
            await Task.WhenAll(frames.Select(f => OpenAsync(kit, a, f, TimeSpan.FromMilliseconds(Random.Shared.Next(1, 60)))));
        }

        await AllPlacesFreeAsync(kit);
        store.Forget(a.Account);
        Assert.Contains(FakePictures.Data, await OpenAsync(kit, a, frames[0], null));
    }

    [Fact]
    public async Task Two_hundred_openings_a_third_of_them_left_end_with_nothing_held_and_nothing_running()
    {
        var (kit, a, frames) = await StartAsync(20);
        await using var _ = kit;
        var store = kit.Kit.App.Services.GetRequiredService<PictureStore>();
        kit.Pictures.Slow = TimeSpan.FromMilliseconds(100);
        foreach (var frame in frames) await OpenAsync(kit, a, frame, null);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var watch = Stopwatch.StartNew();

        using var together = new SemaphoreSlim(12);
        await Task.WhenAll(Enumerable.Range(0, 200).OrderBy(_ => Random.Shared.Next()).Select(async i =>
        {
            await together.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                if (i % 17 == 0) store.Forget(a.Account);
                await OpenAsync(kit, a, frames[i % frames.Count], i % 3 == 0 ? TimeSpan.FromMilliseconds(Random.Shared.Next(1, 150)) : null);
            }
            finally { together.Release(); }
        })).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        var took = watch.Elapsed;
        await AllPlacesFreeAsync(kit);
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        var process = Process.GetCurrentProcess();
        var busy = process.TotalProcessorTime;
        await Task.Delay(3000, TestContext.Current.CancellationToken);
        process.Refresh();
        busy = process.TotalProcessorTime - busy;
        var grown = GC.GetTotalMemory(forceFullCollection: true) - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"took {took}, processor time in 3 s of rest {busy}, heap grew {grown / 1024} kB");
        Assert.True(busy < TimeSpan.FromSeconds(1), "something still runs: " + busy);
        Assert.True(grown < 40 * 1024 * 1024, "held after the end: " + grown);
    }
}
