using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Mail.Data.Mailbox;
using Mail.Tests.Fakes;
using Mail.Tests.Mailbox;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mail.Tests.Speed;

/// <summary>
/// The app with the real mailbox factory against <see cref="GmailImap"/>: a person with three accounts, the first a mailbox the size of the owner's (38,573 mails in 54 folders), and Mail's copy filled from it
/// (the sync is not what is measured, so the copy is written directly).
/// </summary>
internal sealed class SpeedKit : IAsyncDisposable
{
    public const int Mails = 38_573, Folders = 54;
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150), SignIn = TimeSpan.FromSeconds(1.5);
    public static readonly string[] Addresses = ["me@example.com", "work@example.com", "club@example.com"];

    public required AppKit Kit { get; init; }
    public required GmailImap Imap { get; init; }
    public Guid Owner { get; private set; }
    public string Token { get; private set; } = "";
    public Guid[] Accounts { get; } = new Guid[3];
    /// <summary>A conversation of three mails, the newest unread: one in the inbox, one sent, one only in All Mail.</summary>
    public GmailMail[] Thread { get; private set; } = [];

    public static async Task<SpeedKit> StartAsync()
    {
        var imap = new GmailImap();
        var main = imap.Account(Addresses[0], Folders);
        main.Fill(Mails - 3);
        var talk = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var first = main.Add("INBOX", "Ben Muster <ben@example.com>", "Meeting", "The first question about the meeting.", arrived: talk);
        var second = main.Add(GmailBox.Sent, "me@example.com", "Re: Meeting", "My own answer.", thread: first.ThreadId, arrived: talk.AddHours(1));
        var third = main.Add(GmailBox.All, "Ben Muster <ben@example.com>", "Re: Meeting", "The newest reply, needle.", thread: first.ThreadId, seen: false,
            html: "<div><table><tr><td>The newest reply, needle.</td></tr></table></div>", arrived: talk.AddHours(2));
        foreach (var address in Addresses[1..]) imap.Account(address, 12).Fill(3000);

        var factoryOptions = new MailServerOptions(GreenMailFixture.AcceptAll, GreenMailFixture.OutboundRules);
        var kit = await AppKit.StartAsync(background: false, services: s => s.AddSingleton<IMailServerFactory>(sp =>
            new MailServerFactory(sp.GetRequiredService<AccountStore>(), sp.GetRequiredService<SecretBox>(), null, factoryOptions)));
        var speed = new SpeedKit { Kit = kit, Imap = imap, Thread = [first, second, third] };
        (speed.Owner, speed.Token) = await kit.AddPersonAsync("Sam Speed", "member");
        var store = kit.App.Services.GetRequiredService<AccountStore>();
        for (var i = 0; i < 3; i++)
        {
            var account = await store.AddAsync(speed.Owner, new AccountDetails("Box " + (i + 1), Addresses[i], "127.0.0.1", imap.Port, "127.0.0.1", 465), GmailImap.Password, null, default);
            speed.Accounts[i] = account.Id;
            await speed.CopyAsync(account.Id, imap.Boxes[Addresses[i]]);
        }
        (imap.CommandDelay, imap.SignInDelay) = (Delay, SignIn);
        imap.Reset();
        return speed;
    }

    public NpgsqlDataSource Db => Kit.App.Services.GetRequiredService<NpgsqlDataSource>();

    private async Task CopyAsync(Guid account, GmailBox box)
    {
        foreach (var folder in box.Folders.Values.Where(f => f.Name is not (GmailBox.All or "[Gmail]" or GmailBox.Starred or GmailBox.Important)))
        {
            var role = folder.Name switch { "INBOX" => "inbox", GmailBox.Sent => "sent", GmailBox.Trash => "trash", GmailBox.Drafts => "drafts", GmailBox.Spam => "junk", _ => "label" };
            await Db.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread) values ($1, $2, $3, $4, $5, $6)", default,
                Owner, account, folder.Name, folder.Name.Split('/')[^1], role, folder.Mails.Values.Count(m => !m.Seen));
            var mails = folder.Mails.ToList();
            if (mails.Count == 0) continue;
            await Db.ExecAsync("""
                insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size, arrived)
                select $1, $2, $3, u, g, t, f, s, d, x, se, st, a, 100, d
                from unnest($4::bigint[], $5::text[], $6::text[], $7::text[], $8::text[], $9::timestamptz[], $10::text[], $11::boolean[], $12::boolean[], $13::boolean[]) as n(u, g, t, f, s, d, x, se, st, a)
                """, default, Owner, account, folder.Name,
                mails.Select(m => (long)m.Key).ToArray(), mails.Select(m => m.Value.MsgId.ToString()).ToArray(), mails.Select(m => m.Value.ThreadId.ToString()).ToArray(),
                mails.Select(m => m.Value.From).ToArray(), mails.Select(m => m.Value.Subject).ToArray(), mails.Select(m => m.Value.Arrived).ToArray(),
                mails.Select(m => m.Value.Text.Length > 200 ? m.Value.Text[..200] : m.Value.Text).ToArray(), mails.Select(m => m.Value.Seen).ToArray(), mails.Select(m => m.Value.Starred).ToArray(),
                mails.Select(m => m.Value.FileBytes > 0).ToArray());
        }
        await Db.ExecAsync("analyze mail_header", default);
    }

    public async Task<Result<TOut>> RunAsync<TIn, TOut>(Func<IServiceProvider, Service<TIn, TOut>> service, TIn input)
    {
        await using var scope = Kit.App.Services.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        await request.ResolveCallerAsync(Token, CancellationToken.None);
        return await request.Run(service(scope.ServiceProvider), input, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await Kit.DisposeAsync();
        await Imap.DisposeAsync();
    }
}
