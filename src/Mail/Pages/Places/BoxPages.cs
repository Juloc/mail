using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web.Settings;
using Mail.Inbox;
using Mail.Outbox;

namespace Mail.Places;

/// <summary>
/// One folder of one account (menu B): the same list as the places, without the column and the filter "Konto", which would say the same on every row. The address names the account and the folder; whose they are is decided by the
/// person's own memory of folders and again by every statement of the list (DATA-01). A folder that is not the person's, or is gone, is "not found".
/// </summary>
[Page("/box/{account}/{folder}", "mail.read"), Budget(Trips = 5, Calls = 4, Kb = 140)]
public sealed class BoxPage(ListMail list, ReadOutboxState outbox, ReadBoxes boxes, Mail.Organize.OrganizeSwitches switches, SaveSettings save, TextCatalog texts) : MailPlacePage(list, outbox, switches, save, Place.Inbox)
{
    protected override async ValueTask<Place?> PlaceAsync(PageContext c)
    {
        var (account, folder, owner) = (c.Route("account"), c.Route("folder"), c.Caller!.UserId);
        if (BoxMenu.Find(owner, account, folder) is not { } box)
        {
            await c.Run(boxes, default(None));          // a folder made a moment ago
            if (BoxMenu.Find(owner, account, folder) is not { } now)
            {
                // a folder of an account of the person's that left goes to the inbox with words; anything else never existed for this person
                if (BoxMenu.Find(owner, account, "inbox") is not null) c.Redirect(Gone.To("/", Gone.Folder));
                else c.Fail(Error.NotFound("mail.folder_not_found", "This folder does not exist."));
                return null;
            }
            box = now;
        }
        return Place.OfBox(box, texts.For(c.Caller.Language, c.Request.Headers.AcceptLanguage));
    }
}

/// <summary>"Konten": the accounts with their folders as a page, for a phone, which has no side menu; without an account it leads to connecting one.</summary>
[Page("/accounts", "mail.read")]
public sealed class AccountsPage(ReadBoxes boxes) : Page
{
    private IReadOnlyList<MenuFold> _folds = [];

    public override async ValueTask Load(PageContext c)
    {
        var read = await c.Run(boxes, default(None));
        if (!read.Ok) { c.Fail(read.Error!); return; }
        _folds = BoxMenu.Folds(c.Caller!.UserId);
    }

    public override void Define(PageBody page)
    {
        page.Title("nav.accounts");
        if (_folds.Count == 0) page.Add(new Card(null, new EmptyState(Ic.User, "mailbox.empty", "mailbox.empty_text", "/settings/mailboxes/new", "mailbox.new", Ic.Plus)));
        else page.Add(new PersonMenuList(_folds));
        // a phone has no side menu with its key beside "Konten": the same way stands in the bar at the top
        page.Add(new ActionBar(null, null, new LinkButton(Mail.Settings.MailboxesPage.Address, "mailbox.title", ButtonKind.Tonal) { IconName = Ic.Sliders }) { Pill = true });
    }
}
