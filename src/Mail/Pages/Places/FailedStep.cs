using Base.Ui;
using Base.Web;
using Mail.Inbox;

namespace Mail.Places;

/// <summary>
/// What a list says when a step on its mails did not work (the address carries the account and the error's code, both checked here): which account, why in words, and whether part of it was done. An unknown code or account says
/// only that nothing was changed, so an address cannot make the page say anything else.
/// </summary>
internal sealed record FailedStep(Guid Account, string Code, bool Partly)
{
    // the codes with words of their own; everything else is "does not answer"
    private static readonly string[] Known = ["organize.no_trash", "organize.no_id", "organize.not_here", "organize.moved_on", "organize.gone_from_trash", "organize.same_folder", "organize.in_trash", "organize.one_account", "organize.no_archive", "organize.too_many", "mail.not_found"];

    public static FailedStep? Read(PageContext c) =>
        Guid.TryParse(c.Query("failed"), out var account) ? new FailedStep(account, c.Query("why") ?? "", c.Query("part") == "1") : null;

    public IComponent Notice(IReadOnlyList<AccountChip> accounts) =>
        new Notice("danger", new Words(accounts.FirstOrDefault(a => a.Id == Account)?.Label, Known.Contains(Code) ? Code : null, Partly));

    private sealed class Words(string? account, string? code, bool partly) : IComponent
    {
        public void Write(ref Html h)
        {
            var name = account is null ? null : Mail.Components.Shown.Of(account);
            if (code is not null) { if (name is not null) { h.Text(name); h.Text(": "); } h.T("err." + code); }
            else if (name is not null) h.T("mail.step_no_answer", "account", name);
            else h.T("mail.step_failed");
            h.Text(" ");
            h.T(partly ? "mail.step_partly" : "mail.step_nothing");
        }
    }
}
