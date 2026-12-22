using System.Collections;
using Base.Web;

namespace Mail.Organize;

/// <summary>
/// Takes a tool out of the app's list of tools, so that it is neither listed nor found nor run. Stopgap for a part base does not have (CODE-07, C-14): base makes its catalogue from every <c>[Tool]</c> service and knows no
/// switch, and the catalogue is internal to <c>Base.Web</c>, so it is changed here by its public members. Anything unexpected stops the start, so a switched-off tool is never offered by mistake. To be replaced by base's own way.
/// </summary>
internal static class HiddenTools
{
    public static void Hide(IServiceProvider services, string tool)
    {
        var type = typeof(BaseApp).Assembly.GetType("Base.Web.ToolCatalog") ?? throw Changed();
        var catalog = services.GetService(type) ?? throw Changed();
        var all = type.GetProperty("All")?.GetValue(catalog) as IList ?? throw Changed();
        var byName = type.GetProperty("ByName")?.GetValue(catalog) as IDictionary ?? throw Changed();
        if (!byName.Contains(tool)) throw Changed();
        byName.Remove(tool);
        for (var i = all.Count - 1; i >= 0; i--)
            if (all[i]!.GetType().GetProperty("Name")?.GetValue(all[i]) as string == tool) all.RemoveAt(i);
    }

    private static InvalidOperationException Changed() => new("The tool catalogue of the base is not as expected: a switched-off tool could not be taken out of it.");
}
