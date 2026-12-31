using System.Collections.Concurrent;
using System.Text;
using Base.Data;
using Base.Service;
using Base.Ui;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Mail.Inbox;

/// <summary>A folder of one account as the menu holds it. <see cref="Count"/> is what its number says: the unread conversations, for the drafts how many there are.</summary>
public sealed record Box(Guid AccountId, string AccountName, string FolderId, string Name, string Role, int Count)
{
    /// <summary>The roles that stand by their own name, in the order of the menu; every other folder stands in the group "Ordner".</summary>
    public static readonly string[] Main = ["inbox", "sent", "drafts", "archive", "trash"];

    public bool IsMain => Main.Contains(Role);

    /// <summary>The account in an address: the first half of its id's first block and more is enough among the few accounts of a person, and a menu of fifty folders stays light.</summary>
    public string AccountKey => KeyOf(AccountId);

    public static string KeyOf(Guid account) => account.ToString("N")[..12];

    /// <summary>The folder in an address: its role's word, else its id in the letters an address may hold.</summary>
    public string Segment => IsMain ? Role : "f-" + Convert.ToBase64String(Encoding.UTF8.GetBytes(FolderId)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public string Path => "/box/" + AccountKey + "/" + Segment;
}

/// <summary>
/// The accounts of each person with their folders, in memory for the menu (menu B, the owner's choice of 23 Dec): a menu reads no database, it is asked for on each page. Every list page reads them anew in its own trip
/// (<see cref="ListMail"/>), so the numbers are as fresh as the list; adding or removing a mailbox reads them too, and the start of the app. One app, one instance. It only decides what the MENU shows and which folder an address
/// means: the lists name the owner in every statement (DATA-01).
/// </summary>
public static class BoxMenu
{
    private sealed record Kept(IReadOnlyList<Box> Boxes, IReadOnlyList<MenuFold> Folds, int Unread);

    private static readonly ConcurrentDictionary<Guid, Kept> Persons = new();

    /// <summary>$1 owner. The accounts by name; in each the places (with the archive folder of a server that has one), then the other folders by name, spam last. Gmail's "starred" and "important" are no folders of the person ("Markiert" stands above the accounts).</summary>
    public const string Sql = """
        select a.id, coalesce(nullif(a.name, ''), a.address), coalesce(s.folder_id, ''), coalesce(s.name, ''), coalesce(s.role, ''),
          case when s.role = 'drafts' then (select count(*)::int from mail_header h where h.owner_id = $1 and h.account_id = s.account_id and h.folder_id = s.folder_id) when s.complete then (select count(distinct case when h.thread_id = '' then h.row_id::text else h.thread_id end)::int from mail_header h where h.owner_id = $1 and h.account_id = s.account_id and h.folder_id = s.folder_id and not h.seen) else coalesce(s.unread, 0) end
        from mail_account a left join mail_sync s on s.account_id = a.id and s.owner_id = a.owner_id and s.role not in ('starred', 'important', 'all')
        where a.owner_id = $1
        order by lower(a.name), lower(a.address), a.id, case s.role when 'inbox' then 0 when 'sent' then 1 when 'drafts' then 2 when 'archive' then 3 when 'trash' then 4 when 'junk' then 6 else 5 end, lower(s.name), s.folder_id
        """;

    public static Box Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5));

    public static void Set(Guid owner, IReadOnlyList<Box> boxes)
    {
        if (boxes.Count == 0) { Persons.TryRemove(owner, out _); return; }
        // the folders of one kind by name as a person counts (Projekt 2 before Projekt 10); the accounts and the kinds keep the statement's order
        boxes = [.. boxes.GroupBy(b => (b.AccountId, b.IsMain ? b.Role : b.Role == "junk" ? "junk" : "own")).SelectMany(g => g.OrderBy(b => b.Name, NaturalOrder.Instance))];
        Persons[owner] = new Kept(boxes, [.. boxes.GroupBy(b => b.AccountId).Select(Fold)], boxes.Where(b => b.Role == "inbox").Sum(b => b.Count));
    }

    /// <summary>How many accounts the menu knows of this person.</summary>
    public static int Accounts(Guid owner) => Persons.TryGetValue(owner, out var kept) ? kept.Folds.Count : 0;

    /// <summary>After a mailbox was added, renamed or removed: the folders known stay, a new account has its inbox until the first sync.</summary>
    public static void Keep(Guid owner, IReadOnlyList<Mail.Data.Mailbox.MailAccount> accounts)
    {
        var known = Persons.TryGetValue(owner, out var kept) ? kept.Boxes : [];
        Set(owner, [.. accounts.SelectMany(a => known.Where(b => b.AccountId == a.Id).Select(b => b with { AccountName = a.Label }).DefaultIfEmpty(new Box(a.Id, a.Label, "", "", "", 0)))]);
    }

    // an account that has not been read yet has its inbox already, so it can be opened
    private static MenuFold Fold(IGrouping<Guid, Box> account)
    {
        var known = account.Where(b => b.FolderId.Length > 0).ToList();
        if (known.All(b => b.Role != "inbox")) known.Insert(0, account.First() with { FolderId = "INBOX", Name = "", Role = "inbox", Count = 0 });
        var own = known.Where(b => !b.IsMain).ToList();
        return new MenuFold(account.First().AccountKey, Ic.User, [.. known.Where(b => b.IsMain).DistinctBy(b => b.Role).Select(b => new MenuEntry(b.Path, "nav." + b.Role) { Badge = Number(b.Count) })], Text: account.First().AccountName)
        {
            Badge = Number(known.Where(b => b.Role == "inbox").Sum(b => b.Count)),
            Inner = own.Count == 0 ? null : new MenuFold(account.First().AccountKey + "-f", Ic.Folder,
                [.. own.Select(b => new MenuEntry(b.Path, b.Role == "junk" ? "nav.junk" : null, b.Role == "junk" ? null : b.Name) { Badge = Number(b.Count) })], "nav.folders"),
        };
    }

    private static MenuBadge Number(int count) => MenuBadge.Of(count, MenuBadgeTone.Quiet);

    public static IReadOnlyList<MenuFold> Folds(Guid owner) => Persons.TryGetValue(owner, out var kept) ? kept.Folds : [];

    /// <summary>The names of the person's own folders (Gmail's labels), each once, for a choice of where mail goes.</summary>
    public static IReadOnlyList<string> Labels(Guid owner) => Persons.TryGetValue(owner, out var kept)
        ? [.. kept.Boxes.Where(b => b.Role == "label" && b.Name.Length > 0).Select(b => b.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(NaturalOrder.Instance)] : [];

    public static int Unread(Guid owner) => Persons.TryGetValue(owner, out var kept) ? kept.Unread : 0;

    /// <summary>The folder an address means, among this person's; null: none of theirs.</summary>
    public static Box? Find(Guid owner, string? account, string? segment)
    {
        if (account is null || segment is null || !Persons.TryGetValue(owner, out var kept)) return null;
        var mine = kept.Boxes.Where(b => b.AccountKey == account).ToList();
        if (mine.FirstOrDefault(b => b.FolderId.Length > 0 && b.Segment == segment) is { } box) return box;
        return mine.Count > 0 && segment == "inbox" ? mine[0] with { FolderId = "INBOX", Name = "", Role = "inbox", Count = 0 } : null;
    }

    /// <summary>The same by a whole path (<c>/box/{account}/{folder}</c>).</summary>
    public static Box? Find(Guid owner, string path) => path.Split('/') is ["", "box", var account, var segment] ? Find(owner, account, segment) : null;

    public static async Task RefreshAsync(NpgsqlDataSource db, Guid owner, CancellationToken ct) => Set(owner, await db.QueryAsync(Sql, Read, ct, owner));
}

/// <summary>Gives base's menu the person's accounts and the number of unread conversations of all inboxes, and fills the memory at the start.</summary>
public sealed class MailMenu(NpgsqlDataSource db) : IPersonMenu, IMenuBadges, IHostedService
{
    public IReadOnlyList<MenuFold> For(Caller caller) => BoxMenu.Folds(caller.UserId);

    public MenuBadge For(Base.Ui.Place place, Caller caller) => place.Path == "/" ? MenuBadge.Of(BoxMenu.Unread(caller.UserId), MenuBadgeTone.Quiet) : MenuBadge.None;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var owner in await db.QueryAsync("select distinct owner_id from mail_account", static r => r.GetGuid(0), cancellationToken)) await BoxMenu.RefreshAsync(db, owner, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
