using System.Diagnostics;
using System.Net;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Reading;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>
/// The worst two mails at once under the Dockerfile's heap settings. Those are read when a process starts, so the test starts itself again with them; the child fills every store to its limit, opens two frames with all
/// the pictures a mail may bring and writes down the most the heap held.
/// </summary>
public sealed class PictureMemoryTests
{
    private const string Child = "MAIL_MEMORY_CHILD";

    [Fact]
    public Task Two_frames_with_all_their_pictures_fit_the_heap_of_the_image() => InChildAsync(nameof(Two_frames_with_all_their_pictures_fit_the_heap_of_the_image), RunAsync);

    [Fact]
    public Task Four_mails_with_their_own_pictures_on_a_slow_line_fit_the_heap_of_the_image() => InChildAsync(nameof(Four_mails_with_their_own_pictures_on_a_slow_line_fit_the_heap_of_the_image), RunOwnAsync);

    private static async Task InChildAsync(string test, Func<string, Task> run)
    {
        if (Environment.GetEnvironmentVariable(Child) is { } result)
        {
            await run(result);
            return;
        }
        var file = Path.Combine(Path.GetTempPath(), "mail-memory-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["exec", typeof(PictureMemoryTests).Assembly.Location, "-method", typeof(PictureMemoryTests).FullName + "." + test])
            start.ArgumentList.Add(argument);
        // as the Dockerfile says
        foreach (var (name, value) in new[] { ("gcServer", "0"), ("gcConcurrent", "0"), ("GCConserveMemory", "7"), ("GCHeapHardLimit", "0xC000000"), ("GCgen0size", "0x400000"), ("TieredPGO", "0") })
            start.Environment["DOTNET_" + name] = value;
        start.Environment[Child] = file;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromMinutes(3), TestContext.Current.CancellationToken);
        var said = await output + await errors;
        Assert.True(process.ExitCode == 0 && File.Exists(file), said.Length > 3000 ? said[^3000..] : said);
        TestContext.Current.TestOutputHelper?.WriteLine(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        File.Delete(file);
    }

    // the heap is watched while the answers wait for readers that take nothing yet, then are read
    private static async Task RunOwnAsync(string result)
    {
        long peak = 0;
        var done = false;
        var watcher = new Thread(() => { while (!Volatile.Read(ref done)) { peak = Math.Max(peak, GC.GetTotalMemory(false)); Thread.Sleep(2); } });
        watcher.Start();
        try
        {
            await using var kit = await ReadingKit.StartAsync();
            var a = await kit.PersonAsync("Anna Own");
            var mails = new List<MailHeader>();
            for (var m = 0; m < 4; m++)
            {
                var mail = a.Server.InThread("r" + m, "INBOX", "Ben <ben@example.com>", "Photos", "x");
                a.Server.Body(mail, null, "<table><tr><td>" + new string('x', 200_000) + string.Concat(Enumerable.Range(0, 2).Select(i => $"<img src=\"cid:p{i}\"><img src=\"cid:p{i}\">")) + "</td></tr></table>");
                a.Server.Pictures[mail.GmailId] = [new InlinePicture("p0", "image/png", new byte[1024 * 1024]), new InlinePicture("p1", "image/png", new byte[1024 * 1024])];
                mails.Add(mail);
            }
            await kit.SyncAsync(a);
            Fill(kit.Kit.App.Services);
            var answers = await Task.WhenAll(mails.Select(mail => kit.Kit.Client.SendAsync(kit.Kit.Get(ReadingKit.Address(a, mail.GmailId) + "/html", a.Token), HttpCompletionOption.ResponseHeadersRead)));
            await Task.Delay(TimeSpan.FromSeconds(2));
            foreach (var answer in answers)
            {
                using (answer)
                {
                    var counted = new Counting();
                    await answer.Content.CopyToAsync(counted);
                    Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
                    Assert.True(counted.Bytes > 5 * 1024 * 1024, "the pictures are not in: " + counted.Bytes + " bytes");
                }
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            watcher.Join();
        }
        await File.WriteAllTextAsync(result, $"peak heap {peak / 1024 / 1024} MB of {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024} MB");
        Console.WriteLine(await File.ReadAllTextAsync(result));
    }

    private static void Fill(IServiceProvider services)
    {
        var html = services.GetRequiredService<HtmlStore>();
        var pictures = services.GetRequiredService<PictureStore>();
        var memory = services.GetRequiredService<MailMemory>();
        for (var i = 0; i < 80; i++)
        {
            Guid person = new($"00000000-0000-0000-0000-{i / 8:000000000000}"), account = Guid.NewGuid();
            if (i * 1024L * 1024 < HtmlStore.TotalLimit) html.Put(person, account, "h" + i, new string('h', 512 * 1024 - 100));
            if (i * 1024L * 1024 < PictureStore.TotalLimit) pictures.Put(person, account, "p" + i, new OutsidePicture(new byte[1024 * 1024 - 1000], "image/png"));
            if (i * 1024L * 1024 < MailMemory.Limit)
                memory.Put(person, account, new ThreadMail(new MailHeader("INBOX", 1, "m" + i, "t", "a@example.com", "s", DateTimeOffset.UtcNow, "", true, false, false, 1), [], [], null, new string('m', 512 * 1024 - 1000), [], []));
        }
    }

    /// <summary>As much as the real fetcher would hand over: pictures of its largest size until the total of one mail is used.</summary>
    private sealed class Full : IOutsidePictures
    {
        public Task<IReadOnlyDictionary<string, OutsidePicture?>> FetchAsync(IReadOnlyList<string> addresses, long totalBytes, CancellationToken ct)
        {
            var got = new Dictionary<string, OutsidePicture?>();
            foreach (var address in addresses)
            {
                var fits = totalBytes >= OutsidePictures.PictureBytes;
                got[address] = fits ? new OutsidePicture(new byte[OutsidePictures.PictureBytes], "image/png") : null;
                if (fits) totalBytes -= OutsidePictures.PictureBytes;
            }
            return Task.FromResult<IReadOnlyDictionary<string, OutsidePicture?>>(got);
        }
    }

    private static async Task RunAsync(string result)
    {
        long peak = 0;
        var done = false;
        var watcher = new Thread(() => { while (!Volatile.Read(ref done)) { peak = Math.Max(peak, GC.GetTotalMemory(false)); Thread.Sleep(2); } });
        watcher.Start();
        try
        {
            await using var kit = await ReadingKit.StartAsync(pictures: new Full());
            var a = await kit.PersonAsync("Anna Memory");
            var mails = new List<MailHeader>();
            for (var m = 0; m < 2; m++)
            {
                var mail = a.Server.InThread("r" + m, "INBOX", "Ben <ben@example.com>", "Offer", "x");
                a.Server.Body(mail, null, "<table><tr><td>" + new string('x', 200_000) + string.Concat(Enumerable.Range(0, 4).SelectMany(i => Enumerable.Repeat($"<img src=\"https://img.example.net/{m}-{i}.png\">", 4))) + "</td></tr></table>");
                mails.Add(mail);
            }
            await kit.SyncAsync(a);
            Fill(kit.Kit.App.Services);

            var answers = await Task.WhenAll(mails.Select(async mail =>
            {
                using var answer = await kit.Kit.Client.SendAsync(kit.Kit.Get(ReadingKit.Address(a, mail.GmailId) + "/html?pictures=1", a.Token), HttpCompletionOption.ResponseHeadersRead);
                var counted = new Counting();
                await answer.Content.CopyToAsync(counted);
                return (answer.StatusCode, counted.Bytes);
            }));

            foreach (var (status, bytes) in answers)
            {
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.True(bytes > 6 * 1024 * 1024, "the pictures are not in: " + bytes + " bytes");
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            watcher.Join();
        }
        await File.WriteAllTextAsync(result, $"peak heap {peak / 1024 / 1024} MB of {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024} MB");
        Console.WriteLine(await File.ReadAllTextAsync(result));
    }

    private sealed class Counting : Stream
    {
        public long Bytes;
        public override void Write(byte[] buffer, int offset, int count) => Bytes += count;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Bytes;
        public override long Position { get => Bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
