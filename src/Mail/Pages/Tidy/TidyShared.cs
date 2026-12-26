using Base.Core;
using Base.Ui;
using Mail.Inbox;

namespace Mail.Tidy;

/// <summary>What the pages of "Aufräumen" share: the words, symbols and colours of the groups, the words of the targets, the figures and the head with its tabs.</summary>
internal static class TidyWords
{
    private static readonly (string Group, string Icon, int Cat)[] Marks =
    [
        (Groups.Newsletters, Ic.MailOpen, 0), (Groups.Offers, "tag", 5), (Groups.Parcels, Ic.Package, 9), (Groups.Bills, "receipt", 2),
        (Groups.Codes, Ic.Key, 6), (Groups.Appointments, Ic.Calendar, 4), (Groups.Reviews, Ic.Chat, 7), (Groups.Networks, Ic.Users, 3),
    ];

    public static (string Icon, int Cat) Mark(string group)
    {
        foreach (var m in Marks) if (m.Group == group) return (m.Icon, m.Cat);
        return (Ic.Folder, 8);
    }

    public static string Name(ref Html h, string group) => h.Plain("tidy.group." + group);

    public static string Count(ref Html h, long n) => Fmt.Number(ref h, n, 0);

    /// <summary>A text with its number in it; <c>key.one</c> for exactly one.</summary>
    public static string Of(ref Html h, string key, long n) => h.Plain(n == 1 ? key + ".one" : key).Replace("{n}", Count(ref h, n));

    public static string With(ref Html h, string key, params ReadOnlySpan<(string Name, string Value)> values)
    {
        var text = h.Plain(key);
        foreach (var (name, value) in values) text = text.Replace("{" + name + "}", value);
        return text;
    }

    public static string TargetIcon(string target) => target switch { TargetKind.Trash => Ic.Trash, TargetKind.Folder => Ic.Folder, _ => Ic.Archive };

    /// <summary>"Archiv", "Papierkorb" or the folder's name.</summary>
    public static string TargetName(ref Html h, GroupTarget t) => t.Target switch { TargetKind.Trash => h.Plain("tidy.to.trash"), TargetKind.Folder => t.Folder ?? "", _ => h.Plain("tidy.to.archive") };

    /// <summary>"ins Archiv", "in den Papierkorb", "nach „Rechnungen“".</summary>
    public static string Into(ref Html h, GroupTarget t) => t.Target switch
    {
        TargetKind.Trash => h.Plain("tidy.into.trash"),
        TargetKind.Folder => With(ref h, "tidy.into.folder", ("folder", t.Folder ?? "")),
        _ => h.Plain("tidy.into.archive"),
    };

    public static string Day(ref Html h, DateTimeOffset at)
    {
        Span<char> text = stackalloc char[Format.BufferSize];
        var length = Format.ShortDate(text, at, h.Context.Now, h.Context.Zone, h.Texts.Format);
        return new string(text[..length]);
    }

    public static string Time(ref Html h, DateTimeOffset at)
    {
        Span<char> text = stackalloc char[Format.BufferSize];
        return new string(text[..Format.Clock(text, at, h.Context.Zone)]);
    }

    /// <summary>"heute, 21:40", "gestern, 09:00" or "am 5. Dez.".</summary>
    public static string When(ref Html h, DateTimeOffset at)
    {
        var days = (TimeZoneInfo.ConvertTime(h.Context.Now, h.Context.Zone).Date - TimeZoneInfo.ConvertTime(at, h.Context.Zone).Date).Days;
        return days == 0 ? With(ref h, "tidy.when.today", ("time", Time(ref h, at))) : days == 1 ? With(ref h, "tidy.when.yesterday", ("time", Time(ref h, at))) : With(ref h, "tidy.when.day", ("day", Day(ref h, at)));
    }

    /// <summary>One colour per sender, the same as in the lists.</summary>
    public static int Colour(string sender) => Mail.Places.MailListRows.SenderColour(sender);

    public static string Address(string page, params ReadOnlySpan<(string Name, string? Value)> query)
    {
        var text = new System.Text.StringBuilder(page);
        var first = !page.Contains('?');
        foreach (var (name, value) in query)
        {
            if (string.IsNullOrEmpty(value)) continue;
            text.Append(first ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
            first = false;
        }
        return text.ToString();
    }

    /// <summary>The groups a person switched off, from the address: only real group names.</summary>
    public static HashSet<string> Off(string? off) => [.. (off ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(g => Groups.All.Contains(g))];

    public static string? OffText(IReadOnlyCollection<string> off) => off.Count == 0 ? null : string.Join(',', off);
}

/// <summary>The row under the title: "Vorschläge | Regeln n" (and "Verlauf" while there are runs) and the shield that says what is never proposed.</summary>
internal sealed class TidyHead(string current, int? rules, bool runs, string info) : IComponent
{
    public void Write(ref Html h)
    {
        List<NavLink> tabs = [new NavLink("/tidy", "tidy.tab.proposals", current == "proposals")];
        tabs.Add(new NavLink("/tidy/rules", "tidy.tab.rules", current == "rules") { Text = rules is > 0 ? h.Plain("tidy.tab.rules") + " " + TidyWords.Count(ref h, rules.Value) : null });
        if (runs) tabs.Add(new NavLink("/tidy/runs", "tidy.tab.runs", current == "runs"));
        new WorkRow(h.Plain("tidy.title"), new Capsule("tidy.title", [.. tabs]), new LinkButton(info, "tidy.never", ButtonKind.Neutral) { IconName = Ic.Shield, IconOnly = true, Dialog = true }) { NameOnPhone = false }.Write(ref h);
    }
}

/// <summary>The dialog of the shield: what is never proposed.</summary>
internal static class TidyNever
{
    public static DialogCard Dialog(string close) => new("tidy.never", close,
        [new Muted("tidy.never.people"), new Muted("tidy.never.bills"), new Muted("tidy.never.starred"), new Muted("tidy.never.new"), new Muted("tidy.never.back")], [], [new LinkButton(close, "common.close", ButtonKind.Primary)], size: 's');
}
