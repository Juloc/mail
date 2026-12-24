using Base.Accounts;
using Base.Data;
using Base.Web.Net;
using Mail.Data.Mailbox;
using Mail.Mailboxes;
using Mail.Organize;
using Mail.Reading;
using Mail.Tests.Fakes;
using Mail.Workers;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Reading;

/// <summary>Pictures fetched when the mail arrives and kept sealed (decision 62). No test asks a real server or mailbox.</summary>
public sealed class PictureAheadTests
{
    private const string Good = "mx.google.com; dmarc=pass header.from=example.com";
    private const string Sender = "Ben <ben@example.com>";
    private const string A = "https://img.example.net/a.png", B = "https://img.example.net/b.png";
    private static readonly string Rich = $"<table><tr><td>Offer<img src=\"{A}\"></td></tr></table>";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NpgsqlDataSource Db(ReadingKit kit) => kit.Kit.App.Services.GetRequiredService<NpgsqlDataSource>();
    private static KeptPictures Kept(ReadingKit kit) => kit.Kit.App.Services.GetRequiredService<KeptPictures>();
    private static PictureWorker Worker(ReadingKit kit) => kit.Kit.App.Services.GetRequiredService<PictureWorker>();

    private static async Task<long> CountAsync(ReadingKit kit, string table) => await Db(kit).ScalarAsync<long>($"select count(*) from {table}", Ct);

    private static string[] Files(ReadingKit kit) => Directory.Exists(Kept(kit).Folder) ? Directory.GetFiles(Kept(kit).Folder) : [];

    private static Task DueAsync(ReadingKit kit) => Db(kit).ExecAsync("update mail_picture_job set due_at = now() - interval '1 second'", Ct);

    private static async Task RunAsync(ReadingKit kit)
    {
        await DueAsync(kit);
        await Worker(kit).RunOnceAsync(Ct);
    }

    /// <summary>A person whose mailbox was synced once already, with one older mail in it.</summary>
    private static async Task<Reader> SyncedAsync(ReadingKit kit, string name = "Anna Ahead")
    {
        var a = await kit.PersonAsync(name);
        Mail(a, Rich);
        await kit.SyncAsync(a);
        return a;
    }

    private static MailHeader Mail(Reader a, string html, string? authentication = Good, string from = Sender, string folder = "INBOX", TimeSpan? age = null)
    {
        var mail = a.Server.InThread("t" + Guid.NewGuid().ToString("N"), folder, from, "Offer", "x");
        a.Server.Body(mail, null, html);
        a.Server.Arrived[mail.GmailId] = DateTimeOffset.UtcNow - (age ?? TimeSpan.Zero) + TimeSpan.FromSeconds(1);
        if (authentication is not null) a.Server.Authentication[mail.GmailId] = authentication;
        return mail;
    }

    private static async Task<MailHeader> ArrivesAsync(ReadingKit kit, Reader a, string html, string? authentication = Good)
    {
        var mail = Mail(a, html, authentication);
        await kit.SyncAsync(a);
        return mail;
    }

    private static async Task<string> OpenAsync(ReadingKit kit, Reader who, MailHeader mail) =>
        await (await kit.GetAsync(who, ReadingKit.Address(who, mail.GmailId) + "/html?pictures=1")).Content.ReadAsStringAsync(Ct);

    private static Task<IReadOnlyDictionary<string, OutsidePicture?>> OfAsync(ReadingKit kit, Reader who, MailHeader mail, params string[] addresses) =>
        Kept(kit).OfAsync(who.Id, who.Account, mail.GmailId, addresses.Length > 0 ? addresses : [A], Ct);

    [Fact]
    public async Task A_new_mail_is_fetched_after_a_random_wait_and_opening_asks_nobody()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));          // the first sync notes nothing
        var mail = await ArrivesAsync(kit, a, Rich);
        var wait = await Db(kit).ScalarAsync<double>("select extract(epoch from due_at - now())::float8 from mail_picture_job", Ct);
        Assert.InRange(wait, 30, 601);
        await Worker(kit).RunOnceAsync(Ct);
        Assert.Empty(kit.Pictures.Asked);          // not before its time

        await RunAsync(kit);
        Assert.Equal([A], kit.Pictures.Asked);
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
        var file = Assert.Single(Files(kit));
        var sealedBytes = await File.ReadAllBytesAsync(file, Ct);
        Assert.NotEqual(FakePictures.Picture.Data[..4], sealedBytes[..4]);          // sealed
        Assert.Equal(FakePictures.Picture.Data, kit.Kit.App.Services.GetRequiredService<SecretBox>().DecryptBytes(sealedBytes, a.Id));

        Assert.Contains(FakePictures.Data, await OpenAsync(kit, a, mail));
        Assert.Equal([A], kit.Pictures.Asked);          // opening asked no server
    }

    [Fact]
    public async Task Nothing_in_doubt_sent_or_old_is_ever_fetched_and_the_check_comes_before_the_first_address()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        Mail(a, "<table><tr><td><a href=\"https://evil.example.org/\">www.paypal.example.net</a><img src=\"" + A + "\"></td></tr></table>");          // a lie
        Mail(a, Rich, authentication: null);                                      // the sender is not confirmed
        Mail(a, Rich, authentication: "mx.google.com; dmarc=fail header.from=example.com");
        var sent = Mail(a, Rich);
        a.Server.LabelledSent.Add(sent.GmailId);
        Mail(a, Rich, age: TimeSpan.FromDays(3));                                  // old mail, moved back into the inbox
        Mail(a, "<table><tr><td><img src=\"" + A + "\" width=\"1\" height=\"1\"></td></tr></table>");          // a tracking pixel alone
        await kit.SyncAsync(a);
        Assert.Equal(5, await CountAsync(kit, "mail_picture_job"));               // the old one is not even noted

        await RunAsync(kit);
        Assert.Empty(kit.Pictures.Asked);
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("trash")]
    public async Task A_mail_that_shows_up_in_spam_or_the_bin_is_not_fetched_and_loses_what_was_kept(string role)
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        if (role == "junk") a.Server.Folders.Add(new("[Gmail]/Spam", "Spam", "junk", 0));
        var folder = a.Server.Folders.First(f => f.Role == role).Id;
        var kept = await ArrivesAsync(kit, a, Rich);
        await RunAsync(kit);
        var waiting = await ArrivesAsync(kit, a, Rich);

        foreach (var mail in new[] { kept, waiting }) a.Server.Mails.Add(a.Server.Mails.First(m => m.GmailId == mail.GmailId) with { FolderId = folder, Uid = 900 + mail.Uid });
        await kit.SyncAsync(a);
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
        kit.Pictures.Asked.Clear();
        await RunAsync(kit);
        Assert.Empty(kit.Pictures.Asked);
        Assert.Empty(Files(kit));
    }

    [Fact]
    public async Task Moving_to_the_bin_in_the_app_takes_the_pictures_at_once()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var mail = await ArrivesAsync(kit, a, Rich);
        await RunAsync(kit);
        var moved = await kit.RunAsync<MailSelection, Organized>(a, s => ActivatorUtilities.CreateInstance<TrashMail>(s), new MailSelection(a.Account, "INBOX", [mail.GmailId]));
        Assert.True(moved.Ok, moved.Error?.Code);
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
        await Kept(kit).SweepAsync(Ct);
        Assert.Empty(Files(kit));
    }

    [Fact]
    public async Task Another_person_reads_nothing_and_a_file_does_not_open_under_their_id()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var b = await SyncedAsync(kit, "Bert Ahead");
        var mail = await ArrivesAsync(kit, a, Rich);
        await RunAsync(kit);
        Assert.Single(await OfAsync(kit, a, mail));
        Assert.Empty(await Kept(kit).OfAsync(b.Id, a.Account, mail.GmailId, [A], Ct));
        Assert.Empty(await Kept(kit).OfAsync(b.Id, b.Account, mail.GmailId, [A], Ct));

        // the row copied to the other person, pointing at the same file
        await Db(kit).ExecAsync("insert into mail_picture select $1, $2, gmail_id, address_hash, file, size, type, fetched_at, expires_at from mail_picture", Ct, b.Id, b.Account);
        Assert.Empty(await OfAsync(kit, b, mail));
        Assert.Null(kit.Kit.App.Services.GetRequiredService<SecretBox>().DecryptBytes(await File.ReadAllBytesAsync(Assert.Single(Files(kit)), Ct), b.Id));
    }

    [Fact]
    public async Task After_fourteen_days_it_is_gone_and_opening_fetches_as_before()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var mail = await ArrivesAsync(kit, a, Rich);
        await RunAsync(kit);
        var days = await Db(kit).ScalarAsync<double>("select extract(epoch from expires_at - fetched_at)::float8 / 86400 from mail_picture", Ct);
        Assert.Equal(14, days, 3);

        await Db(kit).ExecAsync("update mail_picture set expires_at = now() - interval '1 second'", Ct);
        Assert.Empty(await OfAsync(kit, a, mail));
        await Kept(kit).SweepAsync(Ct);
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
        Assert.Empty(Files(kit));
        kit.Pictures.Asked.Clear();
        Assert.Contains(FakePictures.Data, await OpenAsync(kit, a, mail));
        Assert.Equal([A], kit.Pictures.Asked);
    }

    [Fact]
    public async Task A_person_keeps_only_so_much_and_the_oldest_goes_first()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var services = kit.Kit.App.Services;
        var size = FakePictures.Picture.Data.Length;
        var kept = new KeptPictures(Db(kit), services.GetRequiredService<SecretBox>(), TimeProvider.System, Kept(kit).Folder, personLimit: 2 * size);
        foreach (var id in new[] { "one", "two", "three" })
        {
            await Db(kit).ExecAsync("insert into mail_picture_job (owner_id, account_id, gmail_id, due_at) values ($1, $2, $3, now())", Ct, a.Id, a.Account, id);
            await kept.SaveAsync(a.Id, a.Account, id, new Dictionary<string, OutsidePicture?> { [A] = FakePictures.Picture }, Ct);
        }
        Assert.Equal(["three", "two"], await Db(kit).QueryAsync("select gmail_id from mail_picture order by gmail_id", static r => r.GetString(0), Ct));
        await kept.SweepAsync(Ct);
        Assert.Equal(2, Files(kit).Length);
    }

    [Fact]
    public async Task A_removed_mailbox_and_a_removed_person_take_their_files_along()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var b = await SyncedAsync(kit, "Bert Ahead");
        await ArrivesAsync(kit, a, Rich);
        await ArrivesAsync(kit, b, Rich);
        await RunAsync(kit);
        Assert.Equal(2, Files(kit).Length);

        var removed = await kit.RunAsync<MailboxPick, Base.Service.None>(a, s => ActivatorUtilities.CreateInstance<RemoveMailbox>(s), new MailboxPick(a.Account.ToString("D")));
        Assert.True(removed.Ok);
        await Kept(kit).SweepAsync(Ct);
        Assert.Single(Files(kit));

        await Db(kit).ExecAsync("delete from users where id = $1", Ct, b.Id);
        await Kept(kit).SweepAsync(Ct);
        Assert.Empty(Files(kit));
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
    }

    [Fact]
    public async Task A_picture_that_gives_nothing_is_tried_twice_and_never_again()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        kit.Pictures.Refused.Add(B);
        var mail = await ArrivesAsync(kit, a, $"<table><tr><td><img src=\"{A}\"><img src=\"{B}\"></td></tr></table>");
        await RunAsync(kit);
        Assert.Equal(1, await CountAsync(kit, "mail_picture_job"));
        await RunAsync(kit);
        await RunAsync(kit);
        Assert.Equal([A, B, B], kit.Pictures.Asked);          // what was had is not asked again
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
        var have = await OfAsync(kit, a, mail, A, B);
        Assert.NotNull(have[A]);
        Assert.Null(have[B]);
        await OpenAsync(kit, a, mail);
        Assert.Equal([A, B, B], kit.Pictures.Asked);
    }

    [Fact]
    public async Task After_a_stop_in_the_middle_the_clean_up_leaves_no_orphan()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        var mail = await ArrivesAsync(kit, a, Rich);
        await RunAsync(kit);
        var lost = Assert.Single(Files(kit));
        await File.WriteAllBytesAsync(Path.Combine(Kept(kit).Folder, "written-without-a-row"), [1], Ct);
        File.Delete(lost);
        // a second try that was cut off: not made a third time
        await ArrivesAsync(kit, a, Rich);
        await Db(kit).ExecAsync("update mail_picture_job set tries = 2", Ct);
        kit.Pictures.Asked.Clear();

        await Kept(kit).CleanAsync(Ct);
        await RunAsync(kit);
        Assert.Empty(Files(kit));
        Assert.Equal(0, await CountAsync(kit, "mail_picture"));
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
        Assert.Empty(kit.Pictures.Asked);
        Assert.Empty(await OfAsync(kit, a, mail));
    }

    [Fact]
    public async Task With_little_room_on_the_disk_nothing_is_fetched_ahead()
    {
        await using var kit = await ReadingKit.StartAsync();
        var a = await SyncedAsync(kit);
        await ArrivesAsync(kit, a, Rich);
        var services = kit.Kit.App.Services;
        var full = new KeptPictures(Db(kit), services.GetRequiredService<SecretBox>(), TimeProvider.System, Kept(kit).Folder, free: () => KeptPictures.FreeNeeded - 1);
        await DueAsync(kit);
        await ActivatorUtilities.CreateInstance<PictureAhead>(services, full).RunDueAsync(Ct);
        Assert.Empty(kit.Pictures.Asked);
        Assert.Equal(0, await CountAsync(kit, "mail_picture_job"));
    }

    /// <summary>A sender's server that does not answer until the test lets it.</summary>
    private sealed class Gate : IOutsidePictures
    {
        public readonly TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiting, Most;

        public async Task<IReadOnlyDictionary<string, OutsidePicture?>> FetchAsync(IReadOnlyList<string> addresses, long totalBytes, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref Waiting);
            lock (this) Most = Math.Max(Most, now);
            await Open.Task.WaitAsync(ct);
            Interlocked.Decrement(ref Waiting);
            return addresses.ToDictionary(x => x, OutsidePicture? (x) => FakePictures.Picture);
        }
    }

    [Fact]
    public async Task At_most_two_mails_are_fetched_at_once_and_the_sync_of_the_inbox_goes_on_meanwhile()
    {
        var gate = new Gate();
        await using var kit = await ReadingKit.StartAsync(pictures: gate);
        var a = await SyncedAsync(kit);
        for (var i = 0; i < 3; i++) Mail(a, Rich);
        await kit.SyncAsync(a);
        await DueAsync(kit);
        var running = Worker(kit).RunOnceAsync(Ct);
        for (var i = 0; i < 500 && Volatile.Read(ref gate.Waiting) < 2; i++) await Task.Delay(20, Ct);
        Assert.Equal(2, gate.Waiting);

        var more = await ArrivesAsync(kit, a, Rich);          // the round is not held up, and the mail is in Mail's copy
        Assert.Contains((more.GmailId, false), await kit.CacheAsync(a));
        gate.Open.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(2, gate.Most);
        Assert.Equal(3, await CountAsync(kit, "mail_picture"));
    }
}
