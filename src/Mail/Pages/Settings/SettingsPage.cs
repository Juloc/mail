using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;

namespace Mail.Settings;

/// <summary>The settings of Mail: the base's own areas (the look, the account, the AI, the installation), the person's mailboxes (R3, "Postfächer") and the person's switch for the AI.</summary>
[Page("/settings", Permissions.Session)]
public sealed class SettingsPage(ReadAiState readAi, Mail.Mailboxes.ListMailboxes list) : Page
{
    private AiState _ai = new(false, false, 0, 0);
    private IReadOnlyList<Mail.Data.Mailbox.MailAccount> _mailboxes = [];

    public override async ValueTask Load(PageContext c)
    {
        var ai = await c.Run(readAi, default);
        if (!ai.Ok) { c.Fail(ai.Error!); return; }
        _ai = ai.Value;
        var boxes = await c.Run(list, default);
        if (!boxes.Ok) { c.Fail(boxes.Error!); return; }
        _mailboxes = boxes.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("settings.title").Layout("narrow stack");
        // a phone has no side menu: the areas are a list first (decision 422)
        page.Add(new SettingsAreas());
        page.Add(new MailboxesCard(_mailboxes));
        page.Add(new AiCard(Form, _ai, "/settings"));
    }
}
