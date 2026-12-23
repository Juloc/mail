using System.Net;
using Base.Data;

namespace Mail.Tests.Inbox;

/// <summary>The account tag of a list holds the whole name and fits its column by style (base's <c>fit</c>), never cut by the cell (the owner's fault 5 of 23 Dec). Made-up names only (SEC-06).</summary>
public sealed class AccountTagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> ListAsync(ToolHarness h, Person who, string url) =>
        WebUtility.HtmlDecode(await (await h.Kit.Client.SendAsync(h.Kit.Get(url, who.Session), Ct)).Content.ReadAsStringAsync(Ct));

    private static async Task SeedAsync(ToolHarness h, Person who, Guid account, string gmail)
    {
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role) values ($1, $2, 'INBOX', 'Inbox', 'inbox') on conflict do nothing", Ct, who.Id, account);
        await h.Data.Write.ExecAsync("insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size) values ($1, $2, 'INBOX', 1, $3, $3, 'Ben <ben@example.com>', 'Hello', now(), 'x', true, false, false, 10)",
            Ct, who.Id, account, gmail);
    }

    [Theory]
    [InlineData("Arbeit", "c-w-n")]
    [InlineData("Familienkonto", "c-w-m")]
    [InlineData("Vereinsvorstand Musterstadt", "c-w-w")]
    public async Task The_column_is_as_wide_as_the_longest_name(string name, string width)
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (other, _) = await h.AddAccountAsync(mia, "mia.other@example.com", name);
        await SeedAsync(h, mia, mia.Account, "a");
        await SeedAsync(h, mia, other, "b");

        var page = await ListAsync(h, mia, "/");
        Assert.Matches($"<th[^>]*class=\"[^\"]*{width}[^\"]*\"[^>]*>(?:(?!</th>).)*Konto|<th[^>]*class=\"[^\"]*{width}[^\"]*\"[^>]*>(?:(?!</th>).)*Account", page);
        Assert.Contains(">" + name + "</span>", page);
        Assert.DoesNotContain("badge no", page);          // no dot in the tag
    }

    [Fact]
    public async Task A_long_name_stands_whole_in_a_fitting_tag_with_its_title_and_one_account_has_no_column()
    {
        const string name = "Vereinsvorstand und Kassenwart Musterdorf";
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        await SeedAsync(h, mia, mia.Account, "a");
        var one = await ListAsync(h, mia, "/");
        Assert.DoesNotContain("badge cat-soft", one);
        Assert.DoesNotContain("sort=account", one);

        var (other, _) = await h.AddAccountAsync(mia, "mia.other@example.com", name);
        await SeedAsync(h, mia, other, "b");
        var both = await ListAsync(h, mia, "/");
        Assert.Contains($"class=\"badge cat-soft fit\" title=\"{name}\">{name}</span>", both);
        Assert.Contains("sort=account", both);

        var filtered = await ListAsync(h, mia, "/?account=" + other.ToString("D"));
        Assert.DoesNotContain("sort=account", filtered);
        Assert.DoesNotContain("badge cat-soft", filtered);
    }
}
