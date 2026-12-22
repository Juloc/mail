using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Tidy;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Tidy;

/// <summary>A made-up AI: answers by the subject of each mail (a label id or "keep"), counts its calls, remembers what it was sent, and may run a hook while it "thinks" (a level changed under the round's feet).</summary>
internal sealed class FakeTidyAi : ITidyAi
{
    public int Calls { get; private set; }
    public List<string> Texts { get; } = [];
    public Func<string, string?> Choose { get; set; } = _ => "Familie";
    public Func<Task>? WhileThinking { get; set; }
    /// <summary>When set, the AI answers with this text as it is (a broken answer) instead of choosing.</summary>
    public string? Raw { get; set; }
    public Error? Fails { get; set; }

    public async Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct)
    {
        Calls++;
        Texts.Add(text);
        if (WhileThinking is not null) await WhileThinking();
        if (Fails is not null) return Fails;
        if (Raw is not null) return Raw;
        var answer = new JsonObject();
        foreach (var m in JsonNode.Parse(text)!["mails"]!.AsArray()) answer[m!["n"]!.ToString()] = Choose(m["subject"]!.GetValue<string>()) ?? "keep";
        return answer.ToJsonString();
    }
}

/// <summary>The app on a test database with the fake mailbox, a fake AI, one person with one mailbox at a level, and the helpers the tidy tests share.</summary>
internal sealed class TidyKit : IAsyncDisposable
{
    public AppKit Kit { get; private set; } = null!;
    public FakeMailServer Server { get; } = new();
    public FakeMailServerFactory Factory { get; }
    public FakeTidyAi Ai { get; } = new();
    public Guid Owner { get; private set; }
    public string Session { get; private set; } = "";
    public Guid Account { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public DataSources Data => Kit.App.Services.GetRequiredService<DataSources>();
    public TidyRound Round => Kit.App.Services.GetRequiredService<TidyRound>();
    public T Svc<T>() where T : class => Kit.App.Services.GetRequiredService<T>();

    private TidyKit() { Factory = new FakeMailServerFactory(Server); }

    public static async Task<TidyKit> StartAsync(string level)
    {
        var t = new TidyKit();
        t.Kit = await AppKit.StartAsync(background: false, services: s => { s.AddSingleton<IMailServerFactory>(t.Factory); s.AddSingleton<ITidyAi>(t.Ai); });
        (t.Owner, t.Session) = await t.Kit.AddPersonAsync("Anna Test", "member");
        t.Account = (await t.Kit.AddAccountAsync(t.Owner, "me@example.com", "Privat", level)).Id;
        t.Factory.Connect(t.Owner, t.Account);
        return t;
    }

    /// <summary>Puts the mails of the fake server's inbox (and its label) into the sync cache, as a sync round would: the inbox row with its newest UID, the label row, the headers.</summary>
    public async Task SyncCacheAsync()
    {
        var inbox = Server.Mails.Where(m => m.FolderId == "INBOX").ToList();
        await Data.Write.ExecAsync("""
            insert into mail_sync (owner_id, account_id, folder_id, last_uid, synced_at, name, role) values ($1, $2, 'INBOX', $3, now(), 'Posteingang', 'inbox')
            on conflict (account_id, folder_id) do update set last_uid = excluded.last_uid, synced_at = now()
            """, Ct, Owner, Account, (long)inbox.Select(m => m.Uid).DefaultIfEmpty(0u).Max());
        await Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'Familie', 'Familie', 'label') on conflict do nothing", Ct, Owner, Account);
        await Data.Write.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = 'INBOX'", Ct, Owner, Account);
        foreach (var m in inbox)
            await Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet) values ($1, $2, 'INBOX', $3, $4, $5, $6, $7, $8, $9)",
                Ct, Owner, Account, (long)m.Uid, m.GmailId, m.ThreadId, m.From, m.Subject, m.Date, m.Snippet);
    }

    /// <summary>One real sync round of the mailbox (it also writes down the UIDVALIDITY of each folder).</summary>
    public async Task SyncServerAsync()
    {
        await using var server = (await Factory.OpenAsync(Owner, Account, Ct))!;
        await Kit.App.Services.GetRequiredService<Mail.Sync.SyncRound>().RunAsync(Owner, Account, server, Ct);
    }

    /// <summary>Mail that arrives: made-up senders, the subject as given.</summary>
    public void Arrive(params string[] subjects)
    {
        foreach (var s in subjects) Server.Add("INBOX", "Lena Muster <lena@example.com>", s, "made-up text of " + s);
    }

    public async Task SetLevelAsync(string level) =>
        await Data.Write.ExecAsync("update mail_account set cleanup = $3 where owner_id = $1 and id = $2", Ct, Owner, Account, level);

    public Task<List<(string Subject, string State, string Target)>> RowsAsync() =>
        Data.Write.QueryAsync("select subject, state, target_id from mail_tidy where owner_id = $1 order by uid", r => (r.GetString(0), r.GetString(1), r.GetString(2)), Ct, Owner);

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Service<TIn, TOut> service, TIn input)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(Session, Ct);
        return await request.Run(service, input, Ct);
    }

    /// <summary>A kit whose person has a first, silent round behind them (the watermark is set at the mail that is there), then new mail arrives.</summary>
    public async Task SwitchedOnThenArrive(params string[] subjects)
    {
        Arrive("old 1", "old 2");
        await SyncCacheAsync();
        await Round.RunAsync(Ct);                  // the first sight of the level: the watermark, no AI call
        Arrive(subjects);
        await SyncCacheAsync();
    }

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}
