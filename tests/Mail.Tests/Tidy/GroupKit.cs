using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>A made-up AI of the look-through: it answers each kind by its first subject, remembers what it was sent and may run a hook while it "thinks".</summary>
internal sealed class FakeGroupAi : ITidyAi
{
    public int Calls { get; private set; }
    public List<string> Texts { get; } = [];
    public List<string> Systems { get; } = [];
    // by default no answer that counts: a newsletter by the header stays one, everything else is nothing
    public Func<string, string> Choose { get; set; } = _ => "";
    public string? Raw { get; set; }
    public Error? Fails { get; set; }
    public Func<Task>? WhileThinking { get; set; }

    /// <summary>The first subjects of everything that was asked about.</summary>
    public List<string> Asked => [.. Texts.SelectMany(t => JsonNode.Parse(t)!["mails"]!.AsArray()).Select(m => m!["subjects"]![0]!.GetValue<string>())];

    public async Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct)
    {
        Calls++;
        Systems.Add(system);
        Texts.Add(text);
        if (WhileThinking is not null) await WhileThinking();
        if (Fails is not null) return Fails;
        if (Raw is not null) return Raw;
        var answer = new JsonObject();
        foreach (var m in JsonNode.Parse(text)!["mails"]!.AsArray()) answer[m!["n"]!.ToString()] = Choose(m["subjects"]![0]!.GetValue<string>());
        return answer.ToJsonString();
    }
}

/// <summary>
/// The app with the fake mailbox and the fake AI and one person with one mailbox whose folders are copied to their end. <see cref="AddAsync"/> puts a made-up mail into the copy and the fake mailbox;
/// <see cref="LookAsync"/> starts a look-through and runs its job.
/// </summary>
internal sealed class GroupKit : IAsyncDisposable
{
    public const string All = "[Gmail]/All Mail", Inbox = "INBOX", Sent = "[Gmail]/Sent Mail", Trash = "[Gmail]/Trash", Drafts = "[Gmail]/Drafts", Spam = "[Gmail]/Spam", Label = "Familie";

    public AppKit Kit { get; private set; } = null!;
    public FakeMailServer Server { get; } = new();
    public FakeMailServerFactory Factory { get; }
    public FakeGroupAi Ai { get; } = new();
    public Guid Owner { get; private set; }
    public string Session { get; private set; } = "";
    public Guid Account { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public DataSources Data => Kit.App.Services.GetRequiredService<DataSources>();
    public JobWorker Jobs => Kit.App.Services.GetRequiredService<JobWorker>();

    private GroupKit() { Factory = new FakeMailServerFactory(Server); }

    public static async Task<GroupKit> StartAsync(Action<IServiceCollection>? more = null)
    {
        var k = new GroupKit();
        k.Kit = await AppKit.StartAsync(background: false, services: s => { s.AddSingleton<IMailServerFactory>(k.Factory); s.AddSingleton<ITidyAi>(k.Ai); more?.Invoke(s); });
        (k.Owner, k.Session) = await k.Kit.AddPersonAsync("Anna Test", "member");
        k.Account = await k.AccountAsync(k.Owner, "me@example.com");
        return k;
    }

    public async Task<Guid> AccountAsync(Guid owner, string address)
    {
        var account = (await Kit.AddAccountAsync(owner, address, "Privat", "off")).Id;
        Factory.Connect(owner, account);
        foreach (var (folder, role) in new[] { (Inbox, "inbox"), (Sent, "sent"), (Trash, "trash"), (Drafts, "drafts"), (Spam, "junk"), (Label, "label") })
            await Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, complete, synced_at) values ($1, $2, $3, $3, $4, true, now())", Ct, owner, account, folder, role);
        return account;
    }

    private readonly HashSet<string> _regular = [];

    /// <summary>What the header alone makes a newsletter counts only of a sender who sends news regularly: three old news of <paramref name="from"/> that are filed already (in a label), so they are in no group themselves.</summary>
    public async Task RegularAsync(string from, Guid? owner = null, Guid? account = null)
    {
        if (!_regular.Add(from + account)) return;
        for (var i = 0; i < LookSteps.Regular; i++)
        {
            var id = await AddAsync(from, "Bulletin " + (char)('a' + i), folder: Label, days: 80, unsubscribable: true, owner: owner, account: account, regular: false);
            await Data.Write.ExecAsync("update mail_header set pattern = 'bulletin', bill = 0, signs = 0, unsub = true where owner_id = $1 and gmail_id = $2", Ct, owner ?? Owner, id);          // an earlier look-through read it
        }
    }

    /// <summary>A mail 70 days old unless said otherwise. <paramref name="same"/>: the id of a mail that is also in this folder (Gmail's labels). Returns its id.</summary>
    public async Task<string> AddAsync(string from, string subject, string snippet = "made-up text", string folder = Inbox, int days = 70, bool starred = false, bool seen = false,
        bool unsubscribable = false, string to = "", string? thread = null, string? same = null, Guid? owner = null, Guid? account = null, bool regular = true)
    {
        if (unsubscribable && regular) await RegularAsync(from, owner, account);
        var date = DateTimeOffset.UtcNow.AddDays(-days);
        var head = Server.Add(folder, from, subject, snippet, seen, starred, date);
        var id = same ?? head.GmailId;
        if (same is not null) Server.Mails[^1] = head with { GmailId = same };
        if (unsubscribable) Server.Unsubscribable.Add(id);
        await Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size, arrived, to_text)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, false, 100, $9, $13)
            """, Ct, owner ?? Owner, account ?? Account, folder, (long)head.Uid, id, thread ?? "t" + id, from, subject, date, snippet, seen, starred, to);
        return id;
    }

    /// <summary>Many inbox mails at once (70 days old), of <paramref name="senders"/> mailing lists in turn.</summary>
    public async Task AddManyAsync(int count, int senders)
    {
        var date = DateTimeOffset.UtcNow.AddDays(-70);
        var heads = new List<MailHeader>(count);
        for (var i = 0; i < count; i++)
        {
            var head = new MailHeader(Inbox, (uint)(i + 1), "many" + i, "many" + i, $"List {i % senders} <list{i % senders}@example.com>", "News " + i, date, "made-up text", false, false, false, 100);
            heads.Add(head);
            Server.Unsubscribable.Add(head.GmailId);
        }
        Server.Mails.AddRange(heads);
        await Data.Write.ExecAsync("""
            insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, size, arrived)
            select $1, $2, 'INBOX', n.uid, n.id, n.id, n.sender, n.subject, $7, 'made-up text', 100, $7
            from unnest($3::bigint[], $4::text[], $5::text[], $6::text[]) as n(uid, id, sender, subject)
            """, Ct, Owner, Account, heads.Select(h => (long)h.Uid).ToArray(), heads.Select(h => h.GmailId).ToArray(), heads.Select(h => h.From).ToArray(), heads.Select(h => h.Subject).ToArray(), date);
    }

    /// <summary>Starts a run over whole groups and works the queue until nothing is due.</summary>
    public async Task<RunView> TidyAsync(params CleanChoice[] choices)
    {
        var started = await CallAsync<StartTidyRun, CleanInput, RunView>(new CleanInput(choices));
        Assert.True(started.Ok, started.Error?.Code);
        await WorkAsync();
        return await RunViewAsync(started.Value.Id);
    }

    public async Task WorkAsync()
    {
        while (await Jobs.RunOnceAsync(Ct)) { }
    }

    public async Task<RunView> RunViewAsync(Guid id) => (await CallAsync<ReadTidyRun, RunQuery, RunView>(new RunQuery(id))).Value;

    /// <summary>The folders a mail lies in at the mailbox.</summary>
    public string[] Where(string id) => [.. Server.Mails.Where(m => m.GmailId == id).Select(m => m.FolderId).Order(StringComparer.Ordinal)];

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Service<TIn, TOut> service, TIn input, string? session = null)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(session ?? Session, Ct);
        return await request.Run(service, input, Ct);
    }

    public async Task<Result<TOut>> CallAsync<TService, TIn, TOut>(TIn input, string? session = null) where TService : Service<TIn, TOut>
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(session ?? Session, Ct);
        return await request.Run(ActivatorUtilities.CreateInstance<TService>(scope.ServiceProvider), input, Ct);
    }

    public async Task<LookProgress> LookAsync(string? session = null)
    {
        Assert.True((await CallAsync<StartTidyLook, None, LookProgress>(new None(), session)).Ok);
        await Jobs.RunOnceAsync(Ct);
        return (await CallAsync<ReadTidyLook, None, LookProgress>(new None(), session)).Value;
    }

    public async Task<GroupsView> GroupsAsync(string? session = null) => (await CallAsync<ReadTidyGroups, None, GroupsView>(new None(), session)).Value;

    /// <summary>The subjects proposed in each group that holds anything.</summary>
    public async Task<Dictionary<string, List<string>>> ProposedAsync(string? session = null)
    {
        var found = new Dictionary<string, List<string>>();
        foreach (var group in (await GroupsAsync(session)).Groups.Where(g => g.Count > 0))
        {
            var mails = (await CallAsync<ReadTidyMails, GroupMailQuery, GroupMails>(new GroupMailQuery(group.Group, Limit: 100), session)).Value;
            Assert.Equal(group.Count, mails.Total);
            found[group.Group] = [.. mails.Items.Select(m => m.Subject).Order(StringComparer.Ordinal)];
        }
        return found;
    }

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}
