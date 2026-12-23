using Base.Core;
using Base.Service;
using Base.Ui;
using Mail.Inbox;
using Mail.Outbox;

namespace Mail.Places;

/// <summary>
/// One folder of one account (menu B): the same list as the places, without the column and the filter "Konto", which would say the same on every row. The address names the account and the folder; whose they are is decided by the
/// person's own memory of folders and again by every statement of the list (DATA-01). A folder that is not the person's, or is gone, is "not found".
/// </summary>
[Page("/box/{account}/{folder}", "mail.read"), Budget(Trips = 5, Calls = 4, Kb = 140)]
public sealed class BoxPage(ListMail list, ReadOutboxState outbox, ReadBoxes boxes, Mail.Organize.OrganizeSwitches switches, TextCatalog texts) : MailPlacePage(list, outbox, switches, Place.Inbox)
{
    private string _title = "";

    protected override async ValueTask<Place?> PlaceAsync(PageContext c)
    {
        var (account, folder, owner) = (c.Route("account"), c.Route("folder"), c.Caller!.UserId);
        if (BoxMenu.Find(owner, account, folder) is not { } box)
        {
            await c.Run(boxes, default(None));          // a folder made a moment ago
            if (BoxMenu.Find(owner, account, folder) is not { } now) { c.Fail(Error.NotFound("mail.folder_not_found", "This folder does not exist.")); return null; }
            box = now;
        }
        var words = texts.For(c.Caller.Language, c.Request.Headers.AcceptLanguage);
        var name = box.IsMain || box.Role == "junk" ? Mail.Logic.PersonTexts.Plain(words, "nav." + box.Role) : Mail.Components.Shown.Of(box.Name);
        _title = name + " · " + Mail.Components.Shown.Of(box.AccountName);
        return Place.OfBox(box);
    }

    protected override void Title(PageBody page) => page.TitleOf(_title);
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
    }
}
