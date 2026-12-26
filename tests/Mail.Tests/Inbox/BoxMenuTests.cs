using System.Net;
using System.Text.RegularExpressions;
using Base.Data;
using Mail.Inbox;

namespace Mail.Tests.Inbox;

/// <summary>Menu B: each person's accounts with their folders in the menu, and the list of one folder of one account. Made-up names only (SEC-06).</summary>
public sealed class BoxMenuTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, string Html)> PageAsync(ToolHarness h, Person who, string url)
    {
        var response = await h.Kit.Client.SendAsync(h.Kit.Get(url, who.Session), Ct);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)));
    }

    private static string Side(string html) => Regex.Match(html, "<aside class=\"side\".*?</aside>", RegexOptions.Singleline).Value;

    private static async Task FolderAsync(ToolHarness h, Person who, Guid account, string id, string name, string role, int unread, params string[] subjects)
    {
        // copied to its end, so its numbers are counted in the copy
        await h.Data.Write.ExecAsync("insert into mail_sync (owner_id, account_id, folder_id, name, role, unread, complete) values ($1, $2, $3, $4, $5, $6, true) on conflict (account_id, folder_id) do update set name = excluded.name, role = excluded.role, unread = excluded.unread",
            Ct, who.Id, account, id, name, role, unread);
        for (var i = 0; i < subjects.Length; i++)
            await h.Data.Write.ExecAsync("""
                insert into mail_header (owner_id, account_id, folder_id, uid, gmail_id, thread_id, from_text, subject, date, snippet, seen, starred, has_attachments, size)
                values ($1, $2, $3, $4, $5, $5, 'Ben <ben@example.com>', $6, now(), '', false, false, false, 100)
                """, Ct, who.Id, account, id, (long)(i + 1), subjects[i].GetHashCode(StringComparison.Ordinal).ToString("x8"), subjects[i]);
    }

    [Fact]
    public async Task The_menu_holds_the_persons_accounts_and_the_open_one_shows_its_folders()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var (mia, bo) = (await h.AddAsync("Mia"), await h.AddAsync("Bo"));
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Arbeit");
        await FolderAsync(h, mia, work, "INBOX", "Inbox", "inbox", 7, "Offer one");
        await FolderAsync(h, mia, work, "Drafts", "Drafts", "drafts", 0, "Half a mail");
        await FolderAsync(h, mia, work, "Kunden/<b>Nord</b>", "Kunden/<b>Nord</b>", "label", 2, "Mail of the north");
        await FolderAsync(h, mia, work, "sent", "sent", "label", 0, "A label with the name of a place");
        await FolderAsync(h, mia, work, "Sent", "Sent", "sent", 0, "Really sent");
        await FolderAsync(h, mia, work, "Spam", "Spam", "junk", 0);

        var side = Side((await PageAsync(h, mia, "/")).Html);
        Assert.Contains("href=\"/box/" + Box.KeyOf(work) + "/inbox\"", side);
        Assert.Contains("href=\"/box/" + Box.KeyOf(mia.Account) + "/inbox\"", side);          // an account never read has its inbox already
        Assert.DoesNotContain("href=\"/folders\"", side);
        Assert.DoesNotContain("aria-current=\"page\" href=\"/box", side);

        var box = BoxMenu.Folds(mia.Id).Single(f => f.Text == "Arbeit");
        Assert.Equal(["nav.inbox", "nav.sent", "nav.drafts"], box.Entries.Select(e => e.TextKey));
        Assert.Equal((1, 1), (box.Entries[0].Badge.Count, box.Entries[2].Badge.Count));          // unread mails as the copy holds them (the folder's column says 7 and is not believed), and how many drafts there are
        Assert.Equal(["Kunden/<b>Nord</b>", "sent", null], box.Inner!.Entries.Select(e => e.Text));          // spam stands last, by its own word

        // the raw page: a folder's name is text
        var raw = await (await h.Kit.Client.SendAsync(h.Kit.Get(box.Inner.Entries[0].Path, mia.Session), Ct)).Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("<b>Nord</b>", raw);
        Assert.Contains("Mail of the north", raw);
        Assert.DoesNotContain("Offer one", raw);
        Assert.DoesNotContain("sort=account", raw);          // one account: no column and no filter for it
        Assert.DoesNotContain("name=\"account\"", raw);
        Assert.Matches("(?s)aria-current=\"page\".*Nord", Side(raw));

        // a label called as a place is the label, not the place
        var label = (await PageAsync(h, mia, box.Inner.Entries[1].Path)).Html;
        Assert.Contains("A label with the name of a place", label);
        Assert.DoesNotContain("Really sent", label);
        Assert.Contains("Really sent", (await PageAsync(h, mia, box.Entries[1].Path)).Html);

        // another person sees and opens none of it, whatever address they type; the account of an address is never theirs to widen
        Assert.DoesNotContain("Arbeit", (await PageAsync(h, bo, "/")).Html);
        Assert.Equal(HttpStatusCode.NotFound, (await PageAsync(h, bo, box.Entries[0].Path)).Status);
        Assert.DoesNotContain("Offer one", (await PageAsync(h, bo, "/mail/list?box=" + Uri.EscapeDataString(box.Entries[0].Path))).Html);
        Assert.Equal(HttpStatusCode.SeeOther, (await PageAsync(h, mia, "/box/" + Box.KeyOf(work) + "/f-Zm9v")).Status);          // a folder that left: to the inbox, with words
    }

    [Fact]
    public async Task The_live_part_the_way_back_and_the_filters_stay_in_the_folder()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, server) = await h.AddAccountAsync(mia, "mia.work@example.com", "Arbeit");
        server.Add("INBOX", "Ben <ben@example.com>", "Work mail", "text", seen: false);
        await using (var open = (await h.Fake.OpenAsync(mia.Id, work, Ct))!) await h.Svc<Mail.Sync.SyncRound>().RunAsync(mia.Id, work, open, Ct);
        await FolderAsync(h, mia, mia.Account, "INBOX", "Inbox", "inbox", 1, "Home mail");
        var path = "/box/" + Box.KeyOf(work) + "/inbox";
        var page = (await PageAsync(h, mia, path + "?state=unread&account=" + mia.Account.ToString("D"))).Html;
        Assert.Contains("Work mail", page);
        Assert.DoesNotContain("Home mail", page);
        Assert.Contains("/mail/list?box=" + Uri.EscapeDataString(path) + "&state=unread", page);
        Assert.Contains("?from=" + Uri.EscapeDataString(path + "?state=unread"), page);

        // an opened mail keeps the folder: its list, its title and the one marked entry of the menu
        var mail = Regex.Match(page, "href=\"(/mail/[^\"]+)\"").Groups[1].Value;
        Assert.Contains(work.ToString("D"), mail);
        var opened = (await PageAsync(h, mia, mail)).Html;
        Assert.Contains("Arbeit", Regex.Match(opened, "(Posteingang|Inbox) · Arbeit").Value);
        Assert.Single(Regex.Matches(Side(opened), "aria-current=\"page\""));
        var part = (await PageAsync(h, mia, "/mail/list?box=" + Uri.EscapeDataString(path))).Html;
        Assert.Contains("Work mail", part);
        Assert.DoesNotContain("Home mail", part);
    }

    [Fact]
    public async Task The_accounts_page_lists_them_for_a_phone_and_a_removed_mailbox_leaves_the_menu()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Arbeit");
        await FolderAsync(h, mia, work, "Reisen", "Reisen", "label", 0);
        var page = (await PageAsync(h, mia, "/accounts")).Html;
        Assert.Contains("pm-card", page);
        Assert.Contains("Reisen", page);
        await h.Data.Write.ExecAsync("delete from mail_account where id = $1", Ct, work);
        Assert.DoesNotContain("Reisen", (await PageAsync(h, mia, "/")).Html);

        var bo = await h.AddAsync("Bo", connected: false);
        Assert.Contains("/settings/mailboxes/new", (await PageAsync(h, bo, "/accounts")).Html);
    }

    [Fact]
    public async Task A_menu_of_fifty_folders_and_fifty_mails_stays_light()
    {
        await using var h = await ToolHarness.StartAsync(background: false);
        var mia = await h.AddAsync("Mia");
        var (work, _) = await h.AddAccountAsync(mia, "mia.work@example.com", "Arbeit");
        foreach (var account in new[] { mia.Account, work })
            for (var i = 0; i < 27; i++) await FolderAsync(h, mia, account, $"Projekte/Kunde Nummer {i}", $"Projekte/Kunde Nummer {i}", "label", i % 3);
        await FolderAsync(h, mia, work, "INBOX", "Inbox", "inbox", 50, [.. Enumerable.Range(1, 50).Select(i => $"A subject of an ordinary length, number {i}")]);
        var side = Side((await PageAsync(h, mia, "/")).Html);
        TestContext.Current.SendDiagnosticMessage($"side menu: {side.Length} characters");
        Assert.InRange(side.Length, 1, 21_000);          // about 300 letters a folder with a number
    }
}
