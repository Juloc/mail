using System.Reflection;
using System.Runtime.CompilerServices;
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
    /// <summary>A folder the mailbox then calls its trash (null: as the server says).</summary>
    public string? TrashIs { get => _trash.Value; set => _trash.Value = value; }
    private StrongBox<string?> _trash = new(null);
    public Person Who { get; }
    public MailAccount Account { get; }
    public Guid Id => Account.Id;

    public static async Task<RealMail> StartAsync(string address, int imapPort)
    {
        var trash = new StrongBox<string?>(null);
        var h = await ToolHarness.StartAsync(b => b.Services.AddSingleton<IMailServerFactory>(sp =>
            new OtherTrash(new MailServerFactory(sp.GetRequiredService<AccountStore>(), sp.GetRequiredService<SecretBox>(), null, GreenMailFixture.Options), trash)), background: false);
        var who = await h.AddAsync("Mia", connected: false);
        var account = await h.Svc<AccountStore>().AddAsync(who.Id, new AccountDetails("Privat", address, "127.0.0.1", imapPort, "127.0.0.1", 465), GreenMailFixture.Password, null, Ct);
        return new RealMail(h, who, account) { _trash = trash };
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

    /// <summary>The id Mail's copy (and so a list on the screen) names a mail by; empty on a server without mail ids.</summary>
    public async Task<string> CachedIdAsync(string folder, string subject) =>
        (await H.Data.Write.QueryAsync("select gmail_id from mail_header where account_id = $1 and folder_id = $2 and subject = $3", static r => r.GetString(0), Ct, Id, folder, subject)).Single();

    public async Task<List<(uint Uid, string Id, string Subject, bool Seen, bool Starred)>> CacheAsync(string folder) =>
        [.. await H.Data.Write.QueryAsync("select uid, gmail_id, subject, seen, starred from mail_header where account_id = $1 and folder_id = $2 order by uid",
            static r => ((uint)r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4)), Ct, Id, folder)];

    public ValueTask DisposeAsync() => H.DisposeAsync();
}

/// <summary>The app's own factory, whose mailboxes call the folder in <paramref name="trash"/> the trash, when there is one.</summary>
internal sealed class OtherTrash(IMailServerFactory inner, StrongBox<string?> trash) : IMailServerFactory
{
    public async Task<IMailServer?> OpenAsync(Guid ownerId, Guid accountId, CancellationToken ct)
    {
        if (await inner.OpenAsync(ownerId, accountId, ct) is not { } server) return null;
        var other = DispatchProxy.Create<IMailServer, Roles>();
        ((Roles)(object)other).Set(server, trash);
        return other;
    }

    public Task<IReadOnlyList<AccountRef>> ConnectedAccountsAsync(CancellationToken ct) => inner.ConnectedAccountsAsync(ct);

    /// <summary>Every call goes to the real mailbox; only the roles of the folders are changed.</summary>
    public class Roles : DispatchProxy
    {
        private IMailServer _server = null!;
        private StrongBox<string?> _trash = null!;

        public void Set(IMailServer server, StrongBox<string?> trash) => (_server, _trash) = (server, trash);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var answer = method!.Invoke(_server, args);
            return method.Name == nameof(IMailServer.RolesAsync) && _trash.Value is { } folder ? WithTrashAsync((Task<IReadOnlyDictionary<string, string>>)answer!, folder) : answer;
        }

        private static async Task<IReadOnlyDictionary<string, string>> WithTrashAsync(Task<IReadOnlyDictionary<string, string>> roles, string folder) =>
            new Dictionary<string, string>(await roles) { [folder] = "trash" };
    }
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

    /// <summary>Renumbers the folder; answers the id the app holds of the mail and checks that another mail has the number the app knows it by now.</summary>
    private async Task<string> RenumberAsync(RealMail mail, string folder, string subject)
    {
        var (old, id) = (await mail.CachedUidAsync(folder, subject), await mail.CachedIdAsync(folder, subject));
        await server.RenumberAsync(mail.Account.Address, folder);
        Assert.NotEqual(subject, (await OnServerAsync(mail)).Single(m => m.Folder == folder && m.Uid == old).Subject);
        return id;
    }

    [Fact]
    public async Task A_move_after_renumbering_takes_the_chosen_mail_and_leaves_the_one_with_its_old_number()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var id = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var moved = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [id], Projects));
        Assert.True(moved.Ok, moved.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(Projects, Of(after, "two").Folder);
        Assert.Equal(Of(before, "two").Id, Of(after, "two").Id);
        Assert.Equal(before.Where(m => m.Subject != "two"), after.Where(m => m.Subject != "two"));

        // a second try moves nothing: the mail is in the target already, and there is no second Undo
        var again = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [id], Projects));
        Assert.True(again.Ok, again.Error?.Code);
        Assert.Equal((1, 1, Guid.Empty), (again.Value.Count, again.Value.Already, again.Value.Id));
        await using (var s = await mail.OpenAsync())
        {
            var back = await Organizer.MoveOrFindAsync(mail.H.Data.Write, mail.Who.Id, mail.Id, s, Receipts, Projects, [Of(after, "two").Id], Ct);
            Assert.Empty(back.Moved);
            Assert.Equal([Of(after, "two").Id], back.There);
        }
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Theory]
    [InlineData(Trash)]          // somewhere else: the call is refused
    [InlineData(Projects)]       // where the call wants it: told as there already, without an Undo
    public async Task A_move_of_a_mail_another_client_took_away_changes_nothing(string where)
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var id = await RenumberAsync(mail, Receipts, "two");
        await using (var s = await mail.OpenAsync()) await s.MoveAsync(Receipts, [.. (await s.FindAsync(Receipts, [id], Ct)).Values.SelectMany(u => u)], where, Ct);
        var before = await OnServerAsync(mail);
        Assert.Equal(where, Of(before, "two").Folder);

        var moved = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [id], Projects));
        if (where == Projects) Assert.Equal((1, 1, Guid.Empty), (moved.Value.Count, moved.Value.Already, moved.Value.Id));
        else Assert.Equal("organize.moved_on", moved.Error!.Code);
        Assert.Equal(before, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Read_and_star_after_renumbering_change_the_chosen_mail_only_and_Undo_takes_them_back()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var id = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var read = await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, Receipts, [id], true));
        Assert.True(read.Ok, read.Error?.Code);
        var star = await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, Receipts, [id], true));
        Assert.True(star.Ok, star.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(MessageFlags.Seen | MessageFlags.Flagged, Of(after, "two").Flags);
        Assert.Equal(before.Where(m => m.Subject != "two"), after.Where(m => m.Subject != "two"));

        // a second try sets what is set
        Assert.True((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Id, Receipts, [id], true))).Ok);
        Assert.True((await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Id, Receipts, [id], true))).Ok);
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
        // Stalwart never remakes its own trash (see the fixture), so a folder that can be remade stands for it: the app is told that this one is the trash, by its copy and by the mailbox
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        await mail.H.Data.Write.ExecAsync("update mail_sync set role = 'trash' where account_id = $1 and folder_id = $2", Ct, mail.Id, Receipts);
        mail.TrashIs = Receipts;
        var id = await RenumberAsync(mail, Receipts, "two");
        var before = await OnServerAsync(mail);

        var deleted = await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Receipts, [id]));
        Assert.True(deleted.Ok, deleted.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(before.Where(m => m.Subject != "two"), after);

        Assert.Equal("organize.gone_from_trash", (await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Receipts, [id]))).Error!.Code);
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
        var id = await mail.CachedIdAsync(Trash, "two");

        var deleted = await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Trash, [id]));
        Assert.True(deleted.Ok, deleted.Error?.Code);
        var after = await OnServerAsync(mail);
        Assert.Equal(before.Where(m => m.Subject != "two"), after);

        Assert.Equal("organize.gone_from_trash", (await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Id, Trash, [id]))).Error!.Code);
        Assert.Equal(after, await OnServerAsync(mail));
    }

    [Fact]
    public async Task Undo_of_a_move_brings_back_the_right_mail_from_under_250_newer_in_a_renumbered_target()
    {
        await using var mail = await StartAsync(Receipts, "one", "two", "three");
        var moved = await mail.RunAsync<MoveMail, MoveSelection, Organized>(new(mail.Id, Receipts, [await mail.CachedIdAsync(Receipts, "two")], Projects));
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
