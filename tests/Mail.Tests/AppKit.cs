// Made from the base (templates/app/tests/AppKit.cs): the app as a real server in memory on a test database, and a signed-in person.
using System.Net;
using Base.Accounts;
using Base.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Mail.Tests;

/// <summary>
/// The app started in memory (its own migrations and the base's run at the start, in a schema of its own in the test database) and a person with a real session.
/// The database comes from BASE_TEST_DB (<c>base/tools/check.sh</c> and the CI workflow set it); without it a test is skipped on a developer's machine and fails in CI (TEST-01).
/// </summary>
internal sealed class AppKit : IAsyncDisposable
{
    /// <summary>The one name of the test database's setting. A test of its own that needs the database calls <see cref="Database"/> instead of reading a variable of its own.</summary>
    public const string DatabaseVariable = "BASE_TEST_DB";

    /// <summary>The connection string of the test database; skips the test without one on a developer's machine and fails it in CI (TEST-01).</summary>
    public static string Database() => TestDbGuard.Require(DatabaseVariable);

    /// <summary>
    /// The app's hosted services that are background work (a scheduler, an importer, a poller: anything that does something by itself while the app runs). The app lists their classes here;
    /// <c>AppKit.StartAsync(background: false)</c> starts the app without them, so a test of a page or a service is not disturbed by work that nobody asked for. The base's own hosted services are not
    /// background work in this sense and always run. A service registered by its class (<c>AddHostedService&lt;T&gt;()</c>) or by a factory (<c>AddHostedService(sp =&gt; new T(...))</c>, found by the type the factory returns) can be named; a factory that returns the interface (<c>Func&lt;IServiceProvider, IHostedService&gt;</c>) hides its class, so it cannot.
    /// </summary>
    private static readonly Type[] BackgroundWork = [typeof(Mail.Sync.SyncWorker), typeof(Mail.Workers.TidyWorker), typeof(Mail.Workers.CouponWorker), typeof(Mail.Outbox.OutboxWorker), typeof(Base.Web.JobWorker)];     // slice D: tests run a round by hand, never by the clock

    /// <summary>The inbox watcher acts at once on every account a test adds (the store tells it), so it would write the cache under the test's feet: no app of a test hosts it unless the test asks.</summary>
    private static readonly Type[] Watcher = [typeof(Mail.Sync.InboxWatcher)];

    /// <summary>The keeper signs in to every account a test adds (the store tells it): off unless the test asks.</summary>
    private static readonly Type[] Keeper = [typeof(Mail.Workers.ConnectionKeeper)];

    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private const string Ip = "192.0.2.7";

    private readonly string _schema = "t_" + Guid.NewGuid().ToString("N");
    private NpgsqlDataSource _data = null!;
    public WebApplication App { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    /// <param name="configure">Changes the host before it is built: a test registers its own <c>IMailServerFactory</c> (the fake) here.</param>
    /// <param name="services">Lets a test put its own services into the container (slice D: a fake mailbox factory).</param>
    /// <param name="listen">Listens on a free port of this machine instead of the test server.</param>
    /// <param name="watcher">Hosts the inbox watcher, as the app does.</param>
    public static async Task<AppKit> StartAsync(bool background = true, Action<WebApplicationBuilder>? configure = null, Action<IServiceCollection>? services = null, bool watcher = false, bool keeper = false, bool listen = false)
    {
        var admin = Database();
        var kit = new AppKit();
        await using (var source = NpgsqlDataSource.Create(admin)) await using (var cmd = source.CreateCommand($"create schema {kit._schema}")) await cmd.ExecuteNonQueryAsync();
        var connection = new NpgsqlConnectionStringBuilder(admin) { SearchPath = kit._schema, MaxPoolSize = 20, ConnectionIdleLifetime = 15 }.ConnectionString;
        kit._data = NpgsqlDataSource.Create(connection);
        kit.App = MailHost.Build([], b =>
        {
            b.Configuration["BASE_DB"] = connection;
            b.Configuration["BASE_SECRET_KEY"] = Key;
            b.Configuration["BASE_SETUP_CODE"] = "TEST-CODE-0000";
            if (listen) b.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");          // a browser test needs a real address
            else b.WebHost.UseTestServer();
            configure?.Invoke(b);
            services?.Invoke(b.Services);
            // the test server knows no client address: every request comes from the same made-up one, as it would from one browser
            b.Services.AddTransient<IStartupFilter, ClientFilter>();
            Type[] off = [typeof(Mail.Workers.TextFiller), .. background ? [] : BackgroundWork, .. watcher ? [] : Watcher, .. keeper ? [] : Keeper]; // no test hosts the filler: it would open mailboxes at a moment of its own
            b.Host.UseServiceProviderFactory(new WithoutBackgroundWork(off));
        });
        await MailHost.StartAsync(kit.App);
        kit.Client = listen ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(kit.App.Urls.First()) } : kit.App.GetTestClient();
        return kit;
    }

    /// <summary>Takes the listed hosted services out of the registrations at the moment the container is made, after the app has registered everything (so the app's own Build need not know).</summary>
    private sealed class WithoutBackgroundWork(Type[] types) : IServiceProviderFactory<IServiceCollection>
    {
        public IServiceCollection CreateBuilder(IServiceCollection services) => services;

        public IServiceProvider CreateServiceProvider(IServiceCollection services)
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService) && MadeType(d) is { } t && types.Any(x => x.IsAssignableFrom(t))).ToList()) services.Remove(d);
            return new DefaultServiceProviderFactory().CreateServiceProvider(services);
        }

        /// <summary>The class a registration makes: its implementation type, or, for a factory, the type the factory returns (<c>AddHostedService(sp => new T())</c> stores a <c>Func&lt;IServiceProvider, T&gt;</c>).</summary>
        internal static Type? MadeType(ServiceDescriptor d) =>
            d.ImplementationType ?? (d.ImplementationFactory?.GetType() is { IsGenericType: true } f && f.GetGenericTypeDefinition() == typeof(Func<,>) ? f.GetGenericArguments()[1] : null);
    }

    private sealed class ClientFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress ??= IPAddress.Parse(Ip); return n(ctx); });
            next(app);
        };
    }

    /// <summary>A person with a made-up password hash that no password matches (nobody can sign in with it) and a session; returns the id and the cookie value.</summary>
    public async Task<(Guid Id, string Token)> AddPersonAsync(string name, string role)
    {
        var users = App.Services.GetRequiredService<UserStore>();
        var sessions = App.Services.GetRequiredService<SessionStore>();
        var user = await users.CreateAsync(name, "!no-password-matches-this", "made-up-secret", confirmed: true, [], [role], replacePending: false);
        return (user.Id, await sessions.CreateAsync(user.Id, Ip, "test agent"));
    }

    /// <summary>Runs one statement of a script of this test project (a file next to the test binary) with the person's id as $1.</summary>
    public async Task SeedAsync(string file, Guid person)
    {
        await using var cmd = _data.CreateCommand(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, file)));
        cmd.Parameters.Add(new NpgsqlParameter { Value = person });
        await cmd.ExecuteNonQueryAsync();
    }

    public HttpRequestMessage Get(string url, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", Cookies.SessionName(new AppId(MailHost.AppIdValue), https: false) + "=" + token);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (App is not null) await App.DisposeAsync();
        await _data.DisposeAsync();
        await using var admin = NpgsqlDataSource.Create(Database());
        await using var cmd = admin.CreateCommand($"drop schema {_schema} cascade");
        await cmd.ExecuteNonQueryAsync();
    }
}
