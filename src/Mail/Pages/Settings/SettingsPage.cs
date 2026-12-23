using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;

namespace Mail.Settings;

/// <summary>The settings of Mail: the base's own areas (the look, the account, the AI, the installation), the way to the mailboxes (<see cref="MailboxesPage"/>, an area of its own) and the person's switch for the AI.</summary>
[Page("/settings", Permissions.Session)]
public sealed class SettingsPage(ReadAiState readAi) : Page
{
    private AiState _ai = new(false, false, 0, 0);

    public override async ValueTask Load(PageContext c)
    {
        var ai = await c.Run(readAi, default);
        if (!ai.Ok) { c.Fail(ai.Error!); return; }
        _ai = ai.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("settings.title").Layout("narrow stack");
        // a phone has no side menu: the areas are a list first (decision 422)
        page.Add(new SettingsAreas());
        page.Add(new AiCard(Form, _ai, "/settings"));
    }
}
