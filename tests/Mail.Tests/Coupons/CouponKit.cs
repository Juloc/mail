using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Coupons;
using Mail.Data.Mailbox;
using Mail.Tests.Compose;
using Mail.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Mail.Tests.Coupons;

/// <summary>A made-up AI: for every mail it finds one coupon whose code is chosen by the subject (null: no code), counts its calls and remembers what it was sent.</summary>
internal sealed class FakeCouponAi : ICouponAi
{
    public int Calls { get; private set; }
    public List<string> Texts { get; } = [];
    public Func<string, string?> CodeOf { get; set; } = _ => "SPRING10";
    public string Expires { get; set; } = "2027-03-31";
    /// <summary>When set, the AI answers with this text as it is (a broken answer) instead of choosing.</summary>
    public string? Raw { get; set; }
    public Error? Fails { get; set; }

    public Task<Result<string>> AskAsync(Guid userId, string system, string text, int maxTokens, CancellationToken ct)
    {
        Calls++;
        Texts.Add(text);
        if (Fails is not null) return Task.FromResult<Result<string>>(Fails);
        if (Raw is not null) return Task.FromResult<Result<string>>(Raw);
        var answer = new JsonObject();
        foreach (var m in JsonNode.Parse(text)!["mails"]!.AsArray())
        {
            var find = new JsonObject { ["kind"] = "coupon", ["shop"] = "Beispiel Laden", ["value"] = "10 %", ["expires"] = Expires };
            if (CodeOf(m!["subject"]!.GetValue<string>()) is { } code) find["code"] = code;
            answer[m["n"]!.ToString()] = new JsonArray(find);
        }
        return Task.FromResult<Result<string>>(answer.ToJsonString());
    }
}

/// <summary>The app on a test database with the fake mailbox, a fake AI and a clock by hand, one person with one mailbox whose label "Angebote" may be the coupon source, and the helpers the coupon tests share. Made-up mail only (SEC-06).</summary>
internal sealed class CouponKit : IAsyncDisposable
{
    public const string Label = "Angebote";

    public AppKit Kit { get; private set; } = null!;
    public FakeMailServer Server { get; } = new();
    public FakeMailServerFactory Factory { get; }
    public FakeCouponAi Ai { get; } = new();
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    public Guid Owner { get; private set; }
    public string Session { get; private set; } = "";
    public Guid Account { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public DataSources Data => Kit.App.Services.GetRequiredService<DataSources>();
    public T Svc<T>() where T : class => Kit.App.Services.GetRequiredService<T>();
    public CouponRound Round => ActivatorUtilities.CreateInstance<CouponRound>(Kit.App.Services, (TimeProvider)Clock);
    public CouponExpiry Expiry => ActivatorUtilities.CreateInstance<CouponExpiry>(Kit.App.Services, (TimeProvider)Clock);

    private CouponKit()
    {
        Factory = new FakeMailServerFactory(Server);
        Server.Folders.Add(new MailFolder(Label, Label, "label", 0));
    }

    public static async Task<CouponKit> StartAsync()
    {
        var t = new CouponKit();
        t.Kit = await AppKit.StartAsync(background: false, services: s => { s.AddSingleton<IMailServerFactory>(t.Factory); s.AddSingleton<ICouponAi>(t.Ai); });
        (t.Owner, t.Session) = await t.Kit.AddPersonAsync("Anna Test", "member");
        t.Account = (await t.Kit.AddAccountAsync(t.Owner, "me@example.com", "Privat")).Id;
        t.Factory.Connect(t.Owner, t.Account);
        return t;
    }

    /// <summary>Mail that arrives in the label: a made-up shop, the subject and the text as given.</summary>
    public MailHeader Arrive(string subject, string text) => Server.Add(Label, "Beispiel Laden <angebote@example.com>", subject, text, date: Clock.Now);

    /// <summary>Puts the mails of the fake server's label into the sync cache, as a sync round would: the label row with its newest UID, the headers.</summary>
    public async Task SyncCacheAsync()
    {
        var mails = Server.Mails.Where(m => m.FolderId == Label).ToList();
        await Data.Write.ExecAsync("""
            insert into mail_sync (owner_id, account_id, folder_id, last_uid, synced_at, name, role) values ($1, $2, $3, $4, now(), $3, 'label')
            on conflict (account_id, folder_id) do update set last_uid = excluded.last_uid, synced_at = now()
            """, Ct, Owner, Account, Label, (long)mails.Select(m => m.Uid).DefaultIfEmpty(0u).Max());
        await Data.Write.ExecAsync("delete from mail_header where owner_id = $1 and account_id = $2 and folder_id = $3", Ct, Owner, Account, Label);
        foreach (var m in mails)
            await Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)",
                Ct, Owner, Account, Label, (long)m.Uid, m.GmailId, m.ThreadId, m.From, m.Subject, m.Date, m.Snippet);
    }

    public Task SetSourceAsync(string folder, bool promos) =>
        Data.Write.ExecAsync("update mail_account set coupon_folder = $3, coupon_promos = $4 where owner_id = $1 and id = $2", Ct, Owner, Account, folder, promos);

    /// <summary>The label is the source and has a first, silent round behind it (the watermark is set at the mail that is there); then the mails given arrive and are synced.</summary>
    public async Task SwitchedOnThenArrive(params (string Subject, string Text)[] mails)
    {
        Arrive("old 1", "made-up old text");
        Arrive("old 2", "made-up old text");
        await SyncCacheAsync();
        await SetSourceAsync(Label, false);
        await Round.RunAsync(Ct);                  // the first sight of the source: the watermark, no AI call
        foreach (var (subject, text) in mails) Arrive(subject, text);
        await SyncCacheAsync();
    }

    public Task<List<(string Shop, string Code, string Value, DateOnly? Expires, string State)>> RowsAsync() =>
        Data.Write.QueryAsync("select shop, code, value, expires, state from mail_coupon where owner_id = $1 order by code, shop", r => (r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? (DateOnly?)null : DateOnly.FromDateTime(r.GetFieldValue<DateTime>(3)), r.GetString(4)), Ct, Owner);

    /// <summary>A coupon put in by hand (the person's own, or another person's).</summary>
    public async Task<Guid> AddCouponAsync(string shop, DateOnly? expires, Guid? owner = null, string kind = "coupon", string state = "open", string code = "CODE-1")
    {
        var id = Ids.New();
        await Data.Write.ExecAsync("insert into mail_coupon (id, owner_id, account_id, gmail_id, kind, shop, code, value, expires, state) values ($1, $2, $3, $4, $5, $6, $7, '5 €', $8, $9)",
            Ct, id, owner ?? Owner, Account, "g-" + id.ToString("N"), kind, shop, code, expires, state);
        return id;
    }

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Service<TIn, TOut> service, TIn input, string? session = null)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(session ?? Session, Ct);
        return await request.Run(service, input, Ct);
    }

    public ValueTask DisposeAsync() => Kit.DisposeAsync();
}
