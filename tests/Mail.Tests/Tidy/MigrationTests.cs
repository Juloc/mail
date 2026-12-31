using Base.Accounts;
using Base.Data;
using Base.Web;
using Npgsql;

namespace Mail.Tests.Tidy;

/// <summary>The live database has the script 026 and none of 021 to 024 (they were written on their own branch): the start applies the four after it, and 027 and 029, which need them.</summary>
public sealed class MigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_scripts_of_Aufraeumen_run_on_a_database_that_already_has_026()
    {
        var admin = AppKit.Database();
        var schema = "m_" + Guid.NewGuid().ToString("N");
        await using var server = NpgsqlDataSource.Create(admin);
        await server.ExecAsync($"create schema {schema}", Ct);
        try
        {
            await using var data = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(admin) { SearchPath = schema }.ConnectionString);
            var mail = MailHost.Migrations;
            var later = mail.Scripts.Where(s => new[] { "021_", "022_", "023_", "024_", "027_", "029_" }.Any(n => s.Id.Contains(n, StringComparison.Ordinal))).ToList();
            Assert.Equal(6, later.Count);
            var before = MigrationSet.From(mail.Name, [.. mail.Scripts.Except(later)]);
            var live = await new Migrator(data, [AccountsModule.Migrations, BaseApp.Migrations, before]).RunAsync(Ct);
            Assert.Contains(live, id => id.Contains("026_", StringComparison.Ordinal));

            var applied = await new Migrator(data, [AccountsModule.Migrations, BaseApp.Migrations, mail]).RunAsync(Ct);

            Assert.Equal(later.Select(s => s.Id), applied);
            Assert.Equal(0, await data.ScalarAsync<long>("select (select count(*) from mail_look) + (select count(*) from mail_clean_run) + (select count(*) from mail_rule) + (select count(*) from mail_unsubscribe)", Ct));
        }
        finally { await server.ExecAsync($"drop schema {schema} cascade", CancellationToken.None); }
    }
}
