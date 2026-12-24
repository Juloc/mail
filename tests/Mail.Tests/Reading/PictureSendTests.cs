using System.Net;
using System.Net.Sockets;
using System.Text;
using Base.Web.Files;
using Base.Web.Net;
using Mail.Reading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Reading;

/// <summary>An answer with pictures over a real Kestrel to a reader that is slow, or reads nothing.</summary>
public sealed class PictureSendTests
{
    private const string Mark = "data:,a-mark-of-the-test-";

    private sealed class Served : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required int Port { get; init; }
        public PictureBuilds Builds { get; } = new();
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Served> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            Served? served = null;
            var pictures = new OutsidePicture[] { new(new byte[3 * 1024 * 1024], "image/png"), new(new byte[3 * 1024 * 1024], "image/png") };
            app.Run(async context =>
            {
                var answer = new SentMail(LockedHtml.Answer($"<p>mail</p><img src=\"{Mark}0;\"><img src=\"{Mark}1;\"><p>the end</p>", Mark, pictures), LockedHtml.Answer("<p>without</p>", false), served!.Builds);
                try { await answer.ExecuteAsync(context); }
                finally { served.Ended.TrySetResult(); }
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return served = new Served { App = app, Port = new Uri(address).Port };
        }

        public async Task<TcpClient> AskAsync()
        {
            var client = new TcpClient { ReceiveBufferSize = 8 * 1024 };
            await client.ConnectAsync(IPAddress.Loopback, Port);
            await client.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray());
            return client;
        }

        public int FreeSends()
        {
            var held = new List<IDisposable>();
            while (Builds.TrySend() is { } place) held.Add(place);
            foreach (var place in held) place.Dispose();
            return held.Count;
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            Builds.Dispose();
        }
    }

    private static async Task<string> ReadAllAsync(TcpClient client)
    {
        using var all = new MemoryStream();
        await client.GetStream().CopyToAsync(all, TestContext.Current.CancellationToken);
        return Encoding.ASCII.GetString(all.ToArray());
    }

    [Fact]
    public async Task A_reader_that_starts_late_gets_the_whole_mail()
    {
        await using var served = await Served.StartAsync();
        using var client = await served.AskAsync();
        await Task.Delay(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);          // longer than Kestrel waits for by itself

        var got = await ReadAllAsync(client);

        Assert.True(got.Length > 8 * 1024 * 1024, "only " + got.Length);
        Assert.Contains("the end", got);
        await served.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(PictureBuilds.SentAtOnce, served.FreeSends());
    }

    [Fact]
    public async Task A_reader_that_reads_nothing_is_ended_and_holds_no_place_to_make_one()
    {
        await using var served = await Served.StartAsync();
        using var client = await served.AskAsync();
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        using (var soon = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            using var one = await served.Builds.EnterAsync(soon.Token);
            using var two = await served.Builds.EnterAsync(soon.Token);
            Assert.True(one is not null && two is not null);
        }
        Assert.Equal(PictureBuilds.SentAtOnce - 1, served.FreeSends());

        await served.Ended.Task.WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);

        Assert.Equal(PictureBuilds.SentAtOnce, served.FreeSends());
    }

    [Fact]
    public async Task With_every_place_to_send_taken_the_mail_goes_without_pictures()
    {
        await using var served = await Served.StartAsync();
        var held = Enumerable.Range(0, PictureBuilds.SentAtOnce).Select(_ => served.Builds.TrySend()).ToList();

        using var client = await served.AskAsync();
        var got = await ReadAllAsync(client);

        Assert.Contains("<p>without</p>", got);
        Assert.DoesNotContain("data:image", got);
        foreach (var place in held) place!.Dispose();
    }
}
