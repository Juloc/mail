using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Sync;
using Mail.Tests.Mailbox;
using MailKit;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests;

/// <summary>The app with its own mailbox factory against a real server in a container: the services, the sync and the cache are the app's, only the certificate is accepted.</summary>
internal sealed class RealMail : IAsyncDisposable
{
    public const string Receipts = "Receipts", Projects = "Projects";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private RealMail(ToolHarness h, Person who, MailAccount account)
    {
        H = h;
        Who = who;
        Account = account;
    }

    public ToolHarness H { get; }
    public Person Who { get; }
    public MailAccount Account { get; }
    public Guid Id => Account.Id;

    public static async Task<RealMail> StartAsync(string address, int imapPort)
    {
        var h = await ToolHarness.StartAsync(b => b.Services.AddSingleton<IMailServerFactory>(sp =>
            new MailServerFactory(sp.GetRequiredService<AccountStore>(), sp.GetRequiredService<SecretBox>(), null, GreenMailFixture.Options)), background: false);
        var who = await h.AddAsync("Mia", connected: false);
        var account = await h.Svc<AccountStore>().AddAsync(who.Id, new AccountDetails("Privat", address, "127.0.0.1", imapPort, "127.0.0.1", 465), GreenMailFixture.Password, null, Ct);
        return new RealMail(h, who, account);
    }

    public async Task<IMailServer> OpenAsync() => (await H.Svc<IMailServerFactory>().OpenAsync(Who.Id, Id, Ct))!;

    public Task<Result<TOut>> RunAsync<TService, TIn, TOut>(TIn input) where TService : Service<TIn, TOut> => H.RunAsync<TIn, TOut>(Who, H.Svc<TService>(), input);

    public async Task<SyncResult> SyncAsync()
    {
        await using var server = await OpenAsync();
        var result = await H.Svc<SyncRound>().RunAsync(Who.Id, Id, server, Ct);
        Assert.Equal(0, result.Failed);
        return result;
    }

    /// <summary>The number Mail's copy (and so a list on the screen) knows a mail by.</summary>
    public async Task<uint> CachedUidAsync(string folder, string subject) =>
        (uint)(await H.Data.Write.QueryAsync("select uid from mail_header where account_id = $1 and folder_id = $2 and subject = $3", static r => r.GetInt64(0), Ct, Id, folder, subject)).Single();

    public async Task<List<(uint Uid, string Id, string Subject, bool Seen, bool Starred)>> CacheAsync(string folder) =>
        [.. await H.Data.Write.QueryAsync("select uid, gmail_id, subject, seen, starred from mail_header where account_id = $1 and folder_id = $2 order by uid",
            static r => ((uint)r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4)), Ct, Id, folder)];

    public ValueTask DisposeAsync() => H.DisposeAsync();
}

/// <summary>
/// Move, read, star, Undo and delete for good against a server that gives mails a lasting id (EMAILID), with a real UIDVALIDITY change in between (<see cref="StalwartFixture.RenumberAsync"/> proves it). In each test the
/// app still holds the old numbers, and the mail that has the old number now is another one.
/// </summary>
public sealed class RealServerIdTests(StalwartFixture server) : IClassFixture<StalwartFixture>
{
    private const string Receipts = RealMail.Receipts, Projects = RealMail.Projects, Trash = StalwartFixture.Trash;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<RealMail> StartAsync(string folder, params string[] subjects)
    {
        server.RequireDocker();
        var address = server.NextAddress();
        await server.CreateFoldersAsync(address, Receipts, Projects);
        await server.AppendAsync(address, folder, subjects);
        var mail = await RealMail.StartAsync(address, server.ImapPort);
        await mail.SyncAsync();
        return mail;
    }

    private Task<List<OnServer>> OnServerAsync(RealMail mail) => server.MailsAsync(mail.Account.Address);

    private static OnServer Of(List<OnServer> mails, string subject) => mails.Single(m => m.Subject == subject);

    /// <summary>Renumbers the folder; answers the old number of the mail and checks that another mail has it now.</summary>
    private async Task<(uint Old, string Other)> RenumberAsync(RealMail mail, string folder, string subject)
    {
        var old = await mail.CachedUidAsync(folder, subject);
        await server.RenumberAsync(mail.Account.Address, folder);
        var other = (await OnServerAsync(mail)).Single(m => m.Folder == folder && m.Uid == old).Subject;
        Assert.NotEqual(subject, other);
        return (old, other);
    }

    [Fact]
    public async Task A_move_after_renumbering_takes_the_chosen_mail_and_leaves_the_one_with_its_old_number()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var (old, _) = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var moved = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [old], Projects));
        Assert.True(moved.Ok, moved.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(Projects, Of(after, "two").Folder);
        Assert.Equal(Of(before, "two").Id, Of(after, "two").Id);
        Assert.Equal(before.Where(m => m.Subject != "two"), after.Where(m => m.Subject != "two"));

        // a second try: the app's copy has dropped the row, and by the mail's id there is nothing left to move
        Assert.Equal("mail.not_found", (await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [old], Projects))).Error!.Code);
        await using (var s = await mail.OpenAsync())
        {
            var again = await Organizer.MoveOrFindAsync(s, Receipts, Projects, [Of(after, "two").Id], Ct);
            Assert.Empty(again.Moved);
            Assert.Equal([Of(after, "two").Id], again.Already);
        }
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Fact]
    public async Task A_move_of_a_mail_another_client_took_away_changes_nothing()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var (old, _) = await RenumberAsync(mail, Receipts, "two");
        await using (var s = await mail.OpenAsync()) Assert.Single(await Organizer.MoveByIdAsync(s, Receipts, Projects, [Of(await OnServerAsync(mail), "two").Id], Ct));
        var before = await OnServerAsync(mail);

        Assert.Equal("organize.moved_on", (await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [old], Projects))).Error!.Code);
        Assert.Equal(before, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Read_and_star_after_renumbering_change_the_chosen_mail_only_and_Undo_takes_them_back()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var (old, _) = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var read = await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, Receipts, [old], true));
        Assert.True(read.Ok, read.Error?.Code);
        var star = await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, Receipts, [old], true));
        Assert.True(star.Ok, star.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(MessageFlags.Seen | MessageFlags.Flagged, Of(after, "two").Flags);
        Assert.Equal(before.Where(m => m.Subject != "two"), after.Where(m => m.Subject != "two"));

        // a second try sets what is set
        Assert.True((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, Receipts, [old], true))).Ok);
        Assert.True((await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, Receipts, [old], true))).Ok);
        Assert.Equal(after, await OnServerAsync(mail));

        Assert.True((await mail.RunAsync<UndoOrganize, Guid, Undone>(star.Value.Id)).Ok);
        Assert.True((await mail.RunAsync<UndoOrganize, Guid, Undone>(read.Value.Id)).Ok);
        Assert.Equal(before, await OnServerAsync(mail));
        Assert.Equal("organize.undo_none", (await mail.RunAsync<UndoOrganize, Guid, Undone>(read.Value.Id)).Error!.Code);
        Assert.Equal(before, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Delete_for_good_after_renumbering_removes_the_chosen_mail_only()
    {
        // Stalwart never remakes its own trash (see the fixture), so a folder that can be remade stands for it: the app takes a folder's role from its copy
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        await mail.H.Data.Write.ExecAsync("update mail_sync set role = 'trash' where account_id = $1 and folder_id = $2", Ct, mail.Id, Receipts);
        var (old, _) = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var deleted = await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Receipts, [old]));
        Assert.True(deleted.Ok, deleted.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(before.Where(m => m.Subject != "two"), after);

        Assert.Equal("mail.not_found", (await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Receipts, [old]))).Error!.Code);
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Delete_for_good_in_the_servers_trash_leaves_a_mail_another_client_flagged_deleted()
    {
        await using var mail = await StartAsync(Trash, "one", "two", "three");
        using (var other = await server.ConnectAsync(mail.Account.Address))
        {
            var trash = await other.GetFolderAsync(Trash);
            await trash.OpenAsync(FolderAccess.ReadWrite);
            await trash.StoreAsync(new UniqueId((await OnServerAsync(mail)).Single(m => m.Subject == "three").Uid), new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true });
        }
        var before = await OnServerAsync(mail);
        Assert.True(Of(before, "three").Flags.HasFlag(MessageFlags.Deleted));
        var uid = await mail.CachedUidAsync(Trash, "two");

        var deleted = await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Trash, [uid]));
        Assert.True(deleted.Ok, deleted.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(before.Where(m => m.Subject != "two"), after);

        Assert.Equal("mail.not_found", (await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Trash, [uid]))).Error!.Code);
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Undo_of_a_move_brings_back_the_right_mail_from_under_250_newer_in_a_renumbered_target()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var moved = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [await mail.CachedUidAsync(Receipts, "two")], Projects));
        Assert.True(moved.Ok, moved.Error?.Code);
        var target = (await OnServerAsync(mail)).Single(m => m.Folder == Projects);
        await server.AppendAsync(mail.Account.Address, Projects, [.. Enumerable.Range(1, 250).Select(i => "newer " + i)]);
        await server.RenumberAsync(mail.Account.Address, Projects);
        var before = await OnServerAsync(mail);
        Assert.NotEqual("two", before.Single(m => m.Folder == Projects && m.Uid == target.Uid).Subject);

        var undone = await mail.RunAsync<UndoOrganize, Guid, Undone>(moved.Value.Id);
        Assert.True(undone.Ok, undone.Error?.Code);
        Assert.Equal((1, 1), (undone.Value.Count, undone.Value.Total));
        var after = await OnServerAsync(mail);
        Assert.Equal(Receipts, Of(after, "two").Folder);
        Assert.Equal(target.Id, Of(after, "two").Id);
        Assert.Equal(before.Where(m => m.Subject != "two"), after.Where(m => m.Subject != "two"));
        Assert.Contains((Of(after, "two").Uid, target.Id, "two", false, false), await mail.CacheAsync(Receipts));

        Assert.Equal("organize.undo_none", (await mail.RunAsync<UndoOrganize, Guid, Undone>(moved.Value.Id)).Error!.Code);
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Fact]
    public async Task A_sync_round_after_renumbering_fills_the_copy_with_the_servers_numbers_and_drops_the_old_rows()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var old = await mail.CacheAsync(Receipts);
        await server.RenumberAsync(mail.Account.Address, Receipts);

        await mail.SyncAsync();
        var now = (await OnServerAsync(mail)).Where(m => m.Folder == Receipts).Select(m => (m.Uid, m.Id, m.Subject, false, false)).ToList();
        var cache = await mail.CacheAsync(Receipts);
        Assert.Equal(now, cache);
        Assert.Empty(old.Intersect(cache));
        var validity = (await mail.H.Data.Write.QueryAsync("select uid_validity from mail_sync where account_id = $1 and folder_id = $2", static r => r.GetInt64(0), Ct, mail.Id, Receipts)).Single();
        Assert.Equal(await server.ValidityAsync(mail.Account.Address, Receipts), (uint)validity);

        Assert.False((await mail.SyncAsync()).Changed);
        Assert.Equal(cache, await mail.CacheAsync(Receipts));
    }
}
