using Base.Ui;
using Base.Web.Settings;
using Mail.Inbox;
using Microsoft.AspNetCore.Http;

namespace Mail.Places;

/// <summary>
/// The view switch's link says <c>pane=…</c>: the page keeps that choice for the person (<see cref="Arrangement"/>, base's <see cref="SaveSettings"/>, which names the caller) and leads to <c>next</c>, its address without the word.
/// Nothing is stored for a browser that only loads ahead or for a request of another site; a word that is no arrangement is left alone.
/// </summary>
internal static class PaneChoice
{
    /// <summary>True when the request was a choice and the page has been sent on.</summary>
    public static async ValueTask<bool> TakeAsync(PageContext c, SaveSettings save, string next)
    {
        if (c.Query(Arrangement.Param) is not { } pane || !Arrangement.Known(pane)) return false;
        await StoreAsync(c, save, pane);
        c.Redirect(next);
        return true;
    }

    public static async ValueTask StoreAsync(PageContext c, SaveSettings save, string pane)
    {
        var h = c.Request.Headers;
        if (!Arrangement.MayStore(h["Sec-Purpose"].ToString(), h["Purpose"].ToString(), h.TryGetValue("Sec-Fetch-Site", out var site) ? site.ToString() : null)) return;
        await c.Run(save, new SaveSettingsInput([SettingChange.Text(Arrangement.Key, pane)]));
    }

    /// <summary>The address of this request without the choice.</summary>
    public static string Without(PageContext c) => c.Request.Path.ToUriComponent()
        + QueryString.Create(c.Request.Query.Where(q => q.Key != Arrangement.Param).SelectMany(q => q.Value, (q, v) => new KeyValuePair<string, string?>(q.Key, v)));
}
