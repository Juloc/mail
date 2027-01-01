using Microsoft.Extensions.DependencyInjection.Extensions;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Settings;

namespace Mail;

/// <summary>
/// The start app's own part of an app on 1.0: its definition (id, name, roles with their permissions, migrations) and the four calls of the base. Everything else (the data sources,
/// the accounts, the door, the guard, the headers, the texts and files) is the base's.
/// </summary>
public static class MailHost
{
    public const string AppIdValue = "mail";

    public static MigrationSet Migrations => MigrationSet.FromAssembly(typeof(MailHost).Assembly, "mail");

    /// <summary>The app's definition. The roles and their permissions are the one table of SEC-03; the role "admin" holds every permission and names none.</summary>
    public static BaseAppOptions Options => new(AppIdValue, "Mail", typeof(MailHost).Assembly)
    {
        Migrations = [Migrations],
        Description = new Localized("Your own mail app: read, find and write your mail in one calm place.", "Deine eigene Mail-App: Mails lesen, finden und schreiben an einem ruhigen Ort."),
        Icon = "inbox",
        AccentColor = "#89cff0",          // the same colour as --accent-color in Assets/app.css (COLOR-01): a baby blue, as Caddy's
        FilePick = new FilePickOptions(),
        UsesJobs = true,                  // the look-through of Aufräumen (DECISIONS 64) runs on base's job queue, so it goes on after a restart
        // where the reading pane stands, the person's own choice (Mail.Inbox.Arrangement, OPS-03)
        Settings = [SettingRule.OneOf(Mail.Inbox.Arrangement.Key, SettingScope.Person, Mail.Inbox.Arrangement.All)],
        Embeddable = true,                // JulOS shows Mail as a window of its desktop (SHELL-04): frame-ancestors only the linked hub
        // the menu: all inboxes, the starred mails, the person's accounts, the tools; the settings at the foot
        Places =
        [
            new("/", "nav.all", Ic.Inbox, "mail.read", Also: ["/drafts", "/sent", "/trash"]) { BarKey = "nav.inbox" },
            new("/starred", "nav.starred", Ic.Star, "mail.read"),
            // menu B: each person's accounts with their folders stand here in the side menu (MailMenu, base's IPersonMenu); a phone opens them as a page
            new("/accounts", "nav.accounts", Ic.User, "mail.read", Also: ["/box"]) { PersonMenu = true, NavGroup = "nav.accounts", GroupKey = (Mail.Settings.MailboxesPage.Address, "mailbox.manage", Ic.Sliders) },
            // for everyone with a mailbox (the accounts of the menu, from memory); the page itself checks its permission
            new("/tidy", "nav.tidy", Ic.Spark, "mail.write", Check: static c => Mail.Inbox.BoxMenu.Folds(c.UserId).Count > 0) { NavGroup = "nav.tools" },
            // S3: only for a person with a mailbox that has a coupon source (asked from memory, CouponMenu)
            new("/coupons", "nav.coupons", Ic.Coin, "mail.read", Check: Mail.Coupons.CouponMenu.Shows) { NavGroup = "nav.tools" },
            new("/settings", "settings.title", "sliders", Permissions.Session, Foot: true),
            // an area of its own in the settings menu: a computer goes from /settings to the first area and never shows what stands on /settings itself
            new(Mail.Settings.MailboxesPage.Address, "mailbox.title", Ic.Inbox, Permissions.Session, SettingsGroup: "settings.group.mail", SubKey: "mailbox.area_sub"),
        ],
        Roles =
        [
            new(Roles.Admin, new Localized("Administrator", "Administration")),
            new("member", new Localized("Member", "Mitglied"), ["mail.read", "mail.write"]),
            new("viewer", new Localized("Viewer", "Leser"), ["mail.read"]),
        ],
    };

    /// <summary>The one demo right the start app may grant to a connected app (CONTRACT-03), behind the flag <see cref="ConnectDemoFlag"/>: it shows how an app declares its scopes; nothing in the start app reads what it allows.</summary>
    public static ConnectOptions ConnectDemo => new() { Scopes = [new("demo.read", "connect.scope.demo")] };

    /// <summary>The command-line flag that makes the start app offer connect with <see cref="ConnectDemo"/>. Off by default: without it <c>/connect</c> and <c>/api/connect/…</c> are not there.</summary>
    public const string ConnectDemoFlag = "--connect-demo";

    /// <summary>The flag that gives the start app a desk with three made-up apps (decision 398): the search of the desktop at <c>/desk/search</c>, shown in the catalogue's demo desk. It needs connect, so it turns that on too.</summary>
    public const string DeskDemoFlag = "--desk-demo";

    /// <summary>
    /// Makes the app. The connection string comes from the setting BASE_DB. <paramref name="configure"/> lets a test change the host (for example the test server); <paramref name="options"/> lets it
    /// change the app's definition (a place of the menu that only some roles may open).
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null, Func<BaseAppOptions, BaseAppOptions>? options = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        configure?.Invoke(builder);
        var definition = options is null ? Options : options(Options);
        if (args.Contains(ConnectDemoFlag) || args.Contains(DeskDemoFlag)) definition = definition with { Connect = ConnectDemo };
        if (args.Contains(DeskDemoFlag))
            definition = definition with { Desk = new Base.Web.Desk.DeskOptions { OwnPlaces = true, Apps = _ => [new("todo", "Todo", "/icon.svg", "/", Symbol: "check"), new("calendar", "Calendar", "/icon.svg", "https://calendar.example.com/", "dates", Symbol: "calendar"), new("notes", "Notes", "/icon.svg", "https://notes.example.com/", Symbol: "school")] } };
        builder.AddBase(definition);
        // slice F: the outbox sends mail ten seconds after "Senden" (the time of the "Rückgängig"); a mail that will not be sent is told once (DECISIONS 38)
        builder.Services.AddSingleton<Mail.Outbox.OutboxNotice>();
        builder.Services.AddHostedService<Mail.Outbox.OutboxWorker>();
        builder.Services.AddSingleton<Base.Accounts.IAccessEnding, Mail.Outbox.MailAccessEnding>();          // what waits to leave stays when the access ends (C-32)
        // slice D: the sync of the mail headers (one round per person, a worker every 60 seconds) and the live news for the lists
        builder.Services.AddSingleton<Mail.Sync.SyncRound>();
        builder.Services.AddHostedService<Mail.Sync.SyncWorker>();
        // and new mail at once: per account one connection that waits on the inbox (DECISIONS 37)
        builder.Services.AddSingleton<Mail.Sync.InboxWatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Mail.Sync.InboxWatcher>());
        // slice A: the connection to the mailbox (certificates are always checked: the factory gets no options here).
        // TryAdd: a test that put its own factory (the fake) in through `configure` above keeps it.
        builder.Services.TryAddSingleton<Mail.Data.Mailbox.AccountStore>();
        builder.Services.TryAddSingleton<Mail.Data.Mailbox.IMailServerFactory>(sp => new Mail.Data.Mailbox.MailServerFactory(
            sp.GetRequiredService<Mail.Data.Mailbox.AccountStore>(), sp.GetRequiredService<SecretBox>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<Mail.Data.Mailbox.MailServerFactory>()));
        // R3: "Prüfen" and the check before saving open the mailbox's servers; a test puts its own probe in through `configure`
        builder.Services.TryAddSingleton<Mail.Data.Mailbox.IMailboxProbe>(_ => new Mail.Data.Mailbox.MailKitProbe());
        builder.Services.TryAddSingleton<Mail.Mailboxes.MailboxChecker>();
        // the servers of a new mailbox at another server, asked of the address's own domain; a test puts its own in
        builder.Services.TryAddSingleton<Mail.Data.Mailbox.IServerFinder, Mail.Data.Mailbox.ServerFinder>();
        // the reading page: the HTML of opened mails in memory only (DECISIONS 39), and how long it waits for Gmail (a test sets short ones)
        builder.Services.TryAddSingleton(sp => new Mail.Reading.HtmlStore(sp.GetRequiredService<TimeProvider>()));
        builder.Services.TryAddSingleton(Mail.Reading.ReadLimits.Default);
        // pictures from outside in opened mails: fetched by the server, kept a short while in memory (DECISIONS 61)
        builder.Services.TryAddSingleton<Base.Web.Net.IOutsidePictures, Base.Web.Net.OutsidePictures>();
        builder.Services.TryAddSingleton(sp => new Mail.Reading.PictureStore(sp.GetRequiredService<TimeProvider>(), sp.GetService<Mail.Data.Mailbox.AccountStore>()));
        builder.Services.TryAddSingleton<Mail.Reading.PictureBuilds>();
        // ready connections for what a person waits for, the texts of mails opened a moment ago (memory only), reading, marking read and what is made ready beside a list (DECISIONS 51)
        builder.Services.TryAddSingleton(sp => new Mail.Data.Mailbox.MailSessions(sp.GetRequiredService<Mail.Data.Mailbox.IMailServerFactory>(), sp.GetService<Mail.Data.Mailbox.AccountStore>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<Mail.Data.Mailbox.MailSessions>()));
        builder.Services.AddHostedService<Mail.Workers.ConnectionKeeper>();
        // the writing window over every page (base's floating window): one question a page while nothing is being written
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<Mail.Compose.WritingOwners>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Mail.Compose.WritingOwners>());
        builder.Services.AddScoped<IFloatWindow, Mail.Compose.OpenWriting>();
        // the accounts of the menu, from memory
        builder.Services.AddSingleton<Mail.Inbox.MailMenu>();
        builder.Services.AddSingleton<IPersonMenu>(sp => sp.GetRequiredService<Mail.Inbox.MailMenu>());
        builder.Services.AddSingleton<IMenuBadges>(sp => sp.GetRequiredService<Mail.Inbox.MailMenu>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Mail.Inbox.MailMenu>());
        builder.Services.AddScoped<Mail.Compose.WindowPosts>();
        builder.Services.TryAddSingleton(sp => new Mail.Reading.MailMemory(sp.GetRequiredService<TimeProvider>(), sp.GetService<Mail.Data.Mailbox.AccountStore>()));
        // the texts kept on the server, sealed, and who takes the ones not kept yet (DECISIONS 74)
        builder.Services.TryAddSingleton<Mail.Reading.MailTexts>();
        builder.Services.AddSingleton<Mail.Workers.TextFiller>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Mail.Workers.TextFiller>());
        builder.Services.TryAddSingleton<Mail.Reading.MailReader>();
        builder.Services.TryAddSingleton<Mail.Reading.ReadMarks>();
        builder.Services.TryAddSingleton<Mail.Reading.MailWarmup>();
        // the last search answer of a person, for the list beside an opened mail (in memory only)
        builder.Services.TryAddSingleton(sp => new Mail.Inbox.SearchStore(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<Base.Accounts.IPersonChanged, Mail.Inbox.ForgetOnPersonChange>();
        builder.Services.TryAddSingleton<Mail.Reading.FrameMailboxes>();
        // F2: deleting for good is behind one switch (Data/Organize/OrganizeSwitches.cs), off until the owner decides
        builder.Services.TryAddSingleton(new Mail.Organize.OrganizeSwitches());
        // C-33: what a question before a step said would go (in memory only)
        builder.Services.TryAddSingleton<Mail.Organize.Questions>();
        // S2: the AI sorts new inbox mail into the person's labels, once an hour; the AI only through the base's HubAi (AI-01), a test puts its own ITidyAi in
        builder.Services.TryAddSingleton<Mail.Tidy.ITidyAi>(sp => new Mail.Tidy.HubTidyAi(sp.GetRequiredService<HubAi>()));
        builder.Services.AddSingleton<Mail.Tidy.TidyRound>();
        builder.Services.AddHostedService<Mail.Workers.TidyWorker>();
        // Aufräumen (DECISIONS 64): finding groups of old mail, started by the person, run as a job
        builder.Services.AddSingleton<Mail.Tidy.LookSteps>();
        builder.Services.AddSingleton<Mail.Tidy.LookRound>();
        builder.Services.AddSingleton<Base.Web.IJobHandler, Mail.Workers.LookJob>();
        // and tidying them away (DECISIONS 65): a job too, and taken back by one
        builder.Services.AddSingleton<Mail.Tidy.CleanRound>();
        builder.Services.AddSingleton<Base.Web.IJobHandler, Mail.Workers.CleanJob>();
        builder.Services.AddSingleton<Mail.Tidy.Unsubscriber>();
        builder.Services.TryAddSingleton(_ => new Mail.Integrations.UnsubscribePost());          // a test puts its own handler in
        builder.Services.AddSingleton<Mail.Tidy.RuleRunner>();          // "Ab jetzt immer": the sync and the inbox watcher call it when new mail is in the copy
        // S3: the AI makes a coupon list from offer mails of a chosen label and the Gmail tab "Werbung", once an hour; a test puts its own ICouponAi in
        builder.Services.TryAddSingleton<Mail.Coupons.ICouponAi>(sp => new Mail.Coupons.HubCouponAi(sp.GetRequiredService<HubAi>()));
        builder.Services.AddSingleton<Mail.Coupons.CouponRound>();
        builder.Services.AddSingleton<Mail.Coupons.CouponExpiry>();
        builder.Services.AddHostedService<Mail.Workers.CouponWorker>();
        var app = builder.Build();
        app.UseBase();
        app.MapBase();
        if (!app.Services.GetRequiredService<Mail.Organize.OrganizeSwitches>().DeleteForever) Mail.Organize.HiddenTools.Hide(app.Services, "delete_forever");
        app.MapLiveStream("/api/live/mail", "mail.read", caller => Mail.Sync.SyncRound.Topic(caller.UserId));     // slice D: the lists follow new mail
        return app;
    }

    /// <summary>Brings the schema up to date, writes the setup code to the log while there is no account, then starts.</summary>
    public static async Task StartAsync(WebApplication app)
    {
        await app.StartBaseAsync();
        await app.StartAsync();
    }
}

public static class MailProgram
{
    public static async Task Main(string[] args)
    {
        // two helpers for scripts/measure.sh, throwaway data only: a person with a real password hash and known one-time codes, and the code of the moment for a made-up secret
        if (args is ["seed-person", var name, var password, var secret, var recoveryPrefix, var count]) { await MailTools.SeedPersonAsync(name, password, secret, recoveryPrefix, int.Parse(count)); return; }
        if (args is ["code", var key]) { Console.WriteLine(MailTools.CodeNow(key)); return; }

        var app = MailHost.Build(args);
        await MailHost.StartAsync(app);
        await app.WaitForShutdownAsync();
    }
}

/// <summary>
/// What scripts/measure.sh needs to sign in for real: a person whose password is hashed by the base's own hasher, a made-up authenticator secret, and many one-time recovery
/// codes (a code of the app works once per 30 seconds, so a measurement of twenty sign-ins could not use it). Never a real person: the values come from the script.
/// </summary>
internal static class MailTools
{
    public static async Task SeedPersonAsync(string name, string password, string secret, string recoveryPrefix, int count)
    {
        var app = MailHost.Build([]);
        await app.StartBaseAsync();
        var users = app.Services.GetRequiredService<UserStore>();
        var hasher = app.Services.GetRequiredService<PasswordHasher>();
        var codes = Enumerable.Range(1, count).Select(i => RecoveryCodes.Hash($"{recoveryPrefix}-{i:0000}"));
        await users.CreateAsync(name, await hasher.HashAsync(password), secret, confirmed: true, codes, [Roles.Admin], replacePending: false);
    }

    public static string CodeNow(string secret) => Totp.Hotp(Base32.Decode(secret), TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() / Totp.StepSeconds);
}
