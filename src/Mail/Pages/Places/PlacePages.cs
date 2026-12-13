using Base.Ui;

namespace Mail.Places;

/// <summary>
/// A place of Mail before the mailbox exists (step S0): the page's title and the base's empty state, nothing else. Each place is its own class with its own address (PAGE-01);
/// the steps after this one fill them with the list of mail.
/// </summary>
public abstract class PlacePage(string key, string icon) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page)
    {
        page.Title(key + ".title");
        page.Add(new EmptyState(icon, key + ".empty", key + ".empty.text"));
    }
}

[Page("/", "mail.read")] public sealed class InboxPage() : PlacePage("inbox", Ic.Inbox);
[Page("/drafts", "mail.read")] public sealed class DraftsPage() : PlacePage("drafts", Ic.Edit);
[Page("/sent", "mail.read")] public sealed class SentPage() : PlacePage("sent", Ic.Share);
[Page("/folders", "mail.read")] public sealed class FoldersPage() : PlacePage("folders", Ic.Folder);
[Page("/starred", "mail.read")] public sealed class StarredPage() : PlacePage("starred", Ic.Star);
[Page("/trash", "mail.read")] public sealed class TrashPage() : PlacePage("trash", Ic.Trash);
