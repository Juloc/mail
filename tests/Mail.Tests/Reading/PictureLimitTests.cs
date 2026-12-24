using Base.Ui;
using Base.Web.Files;
using Mail.Reading;
using Microsoft.AspNetCore.Http;

namespace Mail.Tests.Reading;

/// <summary>The shared time of a conversation, the turns of the mails with pictures, and the answer that falls back to the mail without them.</summary>
public sealed class PictureLimitTests
{
    [Fact]
    public void A_look_that_used_up_the_shared_time_is_none_and_so_is_every_later_one()
    {
        var budget = new LookBudget(TimeSpan.FromMilliseconds(50));
        Assert.True(budget.Run(_ => { }));
        Assert.False(budget.Run(ct => ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))));
        var ran = false;
        Assert.False(budget.Run(_ => ran = true));
        Assert.False(ran);
    }

    [Fact]
    public void A_search_that_is_cancelled_stops()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => MailShape.OutsideAddresses("<img src=\"https://a.example.net/p\">", stopped.Token));
        Assert.True(SuspiciousMail.Is("a@example.com", "mx.google.com; dmarc=pass header.from=example.com", "<p>x</p>", spam: false, own: false, stopped.Token));
    }

    [Fact]
    public async Task Two_mails_with_pictures_are_built_at_once_and_a_third_gives_up()
    {
        using var builds = new PictureBuilds();
        using var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var one = await builds.EnterAsync(CancellationToken.None);
        using var two = await builds.EnterAsync(CancellationToken.None);
        Assert.Null(await builds.EnterAsync(soon.Token));
        one!.Dispose();
        one.Dispose();          // once only
        using var three = await builds.EnterAsync(CancellationToken.None);
        Assert.NotNull(three);
        using var again = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.Null(await builds.EnterAsync(again.Token));
    }

    private sealed class Answer(Func<HttpContext, Task> send) : IFileAnswer
    {
        public Task ExecuteAsync(HttpContext httpContext) => send(httpContext);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task When_the_mail_with_pictures_cannot_be_written_the_one_without_is_sent()
    {
        var sent = "";
        using var builds = new PictureBuilds();
        await using (var answer = new SentMail(new Answer(_ => throw new OutOfMemoryException("made up")), new Answer(_ => { sent = "plain"; return Task.CompletedTask; }), builds))
            await answer.ExecuteAsync(new DefaultHttpContext());
        Assert.Equal("plain", sent);
        var free = Enumerable.Range(0, PictureBuilds.SentAtOnce).Select(_ => builds.TrySend()).ToList();
        Assert.DoesNotContain(null, free);
        Assert.Null(builds.TrySend());
        foreach (var place in free) place!.Dispose();
    }
}
