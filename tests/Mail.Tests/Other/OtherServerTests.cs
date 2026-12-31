using Base.Accounts;
using Base.Data;
using Base.Core;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Organize;
using Mail.Reading;
using Mail.Sync;
using Mail.Tests.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace Mail.Tests.Other;

/// <summary>
/// A mailbox at another server than Gmail, the app's own parts against GreenMail: "Prüfen" with its reasons, folders by their German names, archive, trash and back, star and read, the copy of a sent mail and the
/// conversation it joins. Made-up mail and people only.
/// </summary>
[Collection(GreenMailCollection.Name)]
public sealed class OtherServerTests(GreenMailFixture gm)
{
    private static readonly string[] Folders = ["Gesendet", "Papierkorb", "Archiv", "Entwürfe", "Rechnungen"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MailAccount Netz(MailAccount person) => person with { Kind = AccountKind.Other };

    private sealed class Netzpost(ToolHarness h, Person who, MailAccount account) : IAsyncDisposable
    {
        public ToolHarness H { get; } = h;
        public MailAccount Account { get; } = account;
        public Guid Owner => who.Id;

        public async Task<IMailServer> OpenAsync() => (await H.Svc<IMailServerFactory>().OpenAsync(who.Id, Account.Id, Ct))!;

        public Task<Result<TOut>> RunAsync<TService, TIn, TOut>(TIn input) where TService : Service<TIn, TOut> => H.RunAsync<TIn, TOut>(who, H.Svc<TService>(), input);

        public async Task SyncAsync()
        {
            await using var server = await OpenAsync();
            Assert.Equal(0, (await H.Svc<SyncRound>().RunAsync(who.Id, Account.Id, server, Ct)).Failed);
        }

        public async Task<List<(string Folder, string Id, string Subject, string Thread, bool Seen, bool Starred)>> CacheAsync() =>
            [.. await H.Data.Write.QueryAsync("select folder_id, gmail_id, subject, thread_id, seen, starred from mail_header where account_id = $1 order by folder_id, uid",
                static r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetBoolean(5)), Ct, Account.Id)];

        public async Task<string> IdAsync(string folder, string subject) => (await CacheAsync()).Single(m => m.Folder == folder && m.Subject == subject).Id;

        /// <summary>The subjects the server holds in a folder.</summary>
        public async Task<string[]> OnServerAsync(string folder)
        {
            await using var server = await OpenAsync();
            return [.. (await server.HeadersAsync(folder, 0, 100, Ct)).Select(h => h.Subject).Order(StringComparer.Ordinal)];
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private async Task<Netzpost> ConnectAsync(MailAccount person)
    {
        var h = await ToolHarness.StartAsync(b => b.Services.AddSingleton<IMailServerFactory>(sp =>
            new MailServerFactory(sp.GetRequiredService<AccountStore>(), sp.GetRequiredService<SecretBox>(), null, GreenMailFixture.Options)), background: false);
        var who = await h.AddAsync("Mia", connected: false);
        var details = AccountDetails.Of(Netz(person)) with { Name = "Netz" };
        var account = await h.Svc<AccountStore>().AddAsync(who.Id, details, GreenMailFixture.Password, null, Ct);
        return new Netzpost(h, who, account);
    }

    [Fact]
    public async Task Check_opens_both_servers_and_says_what_is_wrong()
    {
        gm.RequireDocker();
        var person = Netz(gm.NextAccount());
        await gm.DeliverAsync(person, "unread one", "text");
        var probe = new MailKitProbe(GreenMailFixture.Options);

        Assert.Equal(1, await probe.UnreadAsync(person, GreenMailFixture.Password, Ct));

        async Task<(string Code, string Why)> Fault(MailAccount mailbox, string password = GreenMailFixture.Password, MailServerOptions? options = null)
        {
            var e = await Assert.ThrowsAsync<MailServerException>(() => new MailKitProbe(options ?? GreenMailFixture.Options).UnreadAsync(mailbox, password, Ct));
            return (e.Code.StartsWith("mail.out_", StringComparison.Ordinal) ? "out" : "in", ConnectionFault.Of(e));
        }
        Assert.Equal(("in", "auth_failed"), await Fault(person, "not the password"));
        // the certificate of the test server is its own: without the test's exception it is refused
        Assert.Equal(("in", "certificate"), await Fault(person, options: new MailServerOptions(null, GreenMailFixture.OutboundRules)));
        // without the test's rules an address of this machine is never reached
        Assert.Equal(("in", "server_refused"), await Fault(person, options: new MailServerOptions(GreenMailFixture.AcceptAll)));
        Assert.Equal(("in", "port"), await Fault(person with { ImapPort = 1 }));
        Assert.Equal(("out", "port"), await Fault(person with { SmtpPort = 1 }));
    }

    [Fact]
    public async Task Archive_trash_star_and_read_are_real_steps_in_the_folders_of_the_server()
    {
        gm.RequireDocker();
        var person = gm.NextAccount();
        await gm.CreateFoldersAsync(person, Folders);
        foreach (var subject in new[] { "keep", "file away", "throw away" }) await gm.DeliverAsync(person, subject, "text " + subject);
        await using var mail = await ConnectAsync(person);
        await mail.SyncAsync();
        var roles = (await mail.H.Data.Write.QueryAsync("select folder_id, role from mail_sync where account_id = $1", static r => (r.GetString(0), r.GetString(1)), Ct, mail.Account.Id)).ToDictionary(x => x.Item1, x => x.Item2);
        Assert.Equal(("sent", "trash", "archive", "drafts", "label"), (roles["Gesendet"], roles["Papierkorb"], roles["Archiv"], roles["Entwürfe"], roles["Rechnungen"]));

        var filed = await mail.IdAsync("INBOX", "file away");
        var archived = await mail.RunAsync<ArchiveMail, MailSelection, Organized>(new(mail.Account.Id, "INBOX", [filed]));
        Assert.Null(archived.Error?.Code);
        Assert.Equal(["file away"], await mail.OnServerAsync("Archiv"));
        Assert.Contains(await mail.CacheAsync(), m => m.Folder == "Archiv" && m.Id == filed);
        Assert.Null((await mail.RunAsync<UndoOrganize, Guid, Undone>(archived.Value.Id)).Error?.Code);
        Assert.Empty(await mail.OnServerAsync("Archiv"));

        var gone = await mail.IdAsync("INBOX", "throw away");
        Assert.Null((await mail.RunAsync<TrashMail, MailSelection, Organized>(new(mail.Account.Id, "INBOX", [gone]))).Error?.Code);
        Assert.Equal(["throw away"], await mail.OnServerAsync("Papierkorb"));
        Assert.Null((await mail.RunAsync<RestoreMail, MailSelection, Organized>(new(mail.Account.Id, "Papierkorb", [gone]))).Error?.Code);
        Assert.Equal(["file away", "keep", "throw away"], await mail.OnServerAsync("INBOX"));

        var keep = await mail.IdAsync("INBOX", "keep");
        Assert.Null((await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Account.Id, "INBOX", [keep], true))).Error?.Code);
        Assert.Null((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Account.Id, "INBOX", [keep], true))).Error?.Code);
        await using var server = await mail.OpenAsync();
        var there = (await server.HeadersAsync("INBOX", 0, 10, Ct)).Single(m => m.Subject == "keep");
        Assert.Equal((true, true, keep), (there.Starred, there.Seen, there.GmailId));
    }

    /// <summary>A mailbox whose inbox holds "twice" two times over, synced: both copies have the one made id.</summary>
    private async Task<(Netzpost Mail, string Twice)> WithACopyAsync()
    {
        var person = gm.NextAccount();
        await gm.CreateFoldersAsync(person, Folders);
        foreach (var subject in new[] { "keep", "twice" }) await gm.DeliverAsync(person, subject, "text " + subject);
        await gm.CopyInInboxAsync(person, "twice");
        var mail = await ConnectAsync(person);
        await mail.SyncAsync();
        Assert.Equal(["keep", "twice", "twice"], await mail.OnServerAsync("INBOX"));
        var ids = (await mail.CacheAsync()).Where(m => m.Subject == "twice").Select(m => m.Id).ToList();
        Assert.Equal(2, ids.Count);
        return (mail, Assert.Single(ids.Distinct()));
    }

    [Fact]
    public async Task Archive_trash_and_delete_for_good_take_every_copy_of_a_mail_that_lies_twice_in_a_folder()
    {
        gm.RequireDocker();
        var (mail, twice) = await WithACopyAsync();
        await using var _ = mail;
        async Task<int> CopiesAsync(string folder) => (await mail.CacheAsync()).Count(m => m.Folder == folder && m.Id == twice);

        var archived = await mail.RunAsync<ArchiveMail, MailSelection, Organized>(new(mail.Account.Id, "INBOX", [twice]));
        Assert.Null(archived.Error?.Code);
        Assert.Equal(["keep"], await mail.OnServerAsync("INBOX"));
        Assert.Equal(["twice", "twice"], await mail.OnServerAsync("Archiv"));
        Assert.Equal((2, 0, 2), (archived.Value.Count, await CopiesAsync("INBOX"), await CopiesAsync("Archiv")));
        var back = await mail.RunAsync<UndoOrganize, Guid, Undone>(archived.Value.Id);
        Assert.Equal((2, 2), (back.Value.Count, back.Value.Total));
        Assert.Equal(["keep", "twice", "twice"], await mail.OnServerAsync("INBOX"));

        var trashed = await mail.RunAsync<TrashMail, MailSelection, Organized>(new(mail.Account.Id, "INBOX", [twice]));
        Assert.Null(trashed.Error?.Code);
        Assert.Equal(2, trashed.Value.Count);
        Assert.Equal(["twice", "twice"], await mail.OnServerAsync("Papierkorb"));

        var deleted = await mail.RunAsync<DeleteForever, MailSelection, DeletedMails>(new(mail.Account.Id, "Papierkorb", [twice]));
        Assert.Null(deleted.Error?.Code);
        Assert.Equal((2, 0), (deleted.Value.Count, deleted.Value.Gone));
        Assert.Empty(await mail.OnServerAsync("Papierkorb"));
        Assert.Equal(["keep"], await mail.OnServerAsync("INBOX"));
        Assert.Equal(0, await CopiesAsync("Papierkorb"));
    }

    [Fact]
    public async Task Star_and_read_take_every_copy_of_a_mail_that_lies_twice_in_a_folder()
    {
        gm.RequireDocker();
        var (mail, twice) = await WithACopyAsync();
        await using var _ = mail;
        async Task<(bool, bool)[]> OnServerMarksAsync()
        {
            await using var server = await mail.OpenAsync();
            return [.. (await server.HeadersAsync("INBOX", 0, 10, Ct)).Where(m => m.Subject == "twice").Select(m => (m.Starred, m.Seen))];
        }

        var starred = await mail.RunAsync<SetStar, StarChange, Organized>(new(mail.Account.Id, "INBOX", [twice], true));
        Assert.Null(starred.Error?.Code);
        Assert.Null((await mail.RunAsync<SetRead, ReadChange, Organized>(new(mail.Account.Id, "INBOX", [twice], true))).Error?.Code);
        Assert.Equal([(true, true), (true, true)], await OnServerMarksAsync());
        Assert.Null((await mail.RunAsync<UndoOrganize, Guid, Undone>(starred.Value.Id)).Error?.Code);
        Assert.Equal([(false, true), (false, true)], await OnServerMarksAsync());
    }

    [Fact]
    public async Task A_sent_reply_gets_its_copy_in_Sent_once_and_stands_in_the_conversation()
    {
        gm.RequireDocker();
        var person = gm.NextAccount();
        var other = gm.NextAccount();
        await gm.CreateFoldersAsync(person, Folders);
        var asked = await gm.DeliverAsync(person, "a question", "when?", other.Address);
        await using var mail = await ConnectAsync(person);
        await using (var server = await mail.OpenAsync())
        {
            var reply = new OutgoingMail([other.Address], [], [], "Re: a question", "tomorrow", asked, [], "reply-1@example.com", [asked]);
            await server.SendAsync(reply, Ct);
            Assert.False(await server.WasSentAsync("reply-1@example.com", Ct));          // the server files nothing by itself
            await server.KeepSentAsync(reply, Ct);
            await server.KeepSentAsync(reply, Ct);
            Assert.True(await server.WasSentAsync("reply-1@example.com", Ct));
        }
        Assert.Equal(["Re: a question"], await mail.OnServerAsync("Gesendet"));

        await mail.SyncAsync();
        var cache = await mail.CacheAsync();
        var (question, answer) = (cache.Single(m => m.Folder == "INBOX"), cache.Single(m => m.Folder == "Gesendet"));
        Assert.Equal(question.Thread, answer.Thread);
        Assert.NotEqual("", question.Thread);
        Assert.True(answer.Seen);

        var conversation = (await mail.RunAsync<ReadConversation, ConversationQuery, Conversation>(new(mail.Account.Id, question.Id))).Value;
        Assert.Equal([(answer.Id, true), (question.Id, false)], conversation.Mails.Select(m => (m.Id, m.Own)));
        Assert.True(conversation.Unconfirmed);
    }
}
