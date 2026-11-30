using Microsoft.AspNetCore.Components;

namespace AzureArchitecture.Visualiser.Components.Explorer;

// Changes the address, which the page turns back into a view. Components share it so every change of view can be
// bookmarked and retraced with Back and Forward.
internal sealed class ExplorerNavigator(NavigationManager navigation, Action cancelSearch)
{
    // Parameters that describe one view. They are cleared when another view is opened.
    private static readonly string[] ViewParameters =
        ["q", "trace", "depth", "type", "location", "sub", "source", "sort", "desc", "all"];

    public void Navigate(IReadOnlyDictionary<string, object?> changes, bool replace = false) =>
        navigation.NavigateTo(navigation.GetUriWithQueryParameters(changes), replace: replace);

    public void Set(string name, object? value, bool replace = false) =>
        Navigate(new Dictionary<string, object?> { [name] = value }, replace);

    public void Go(ExplorerView view, string? group = null, string? resource = null, string? select = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var changes = new Dictionary<string, object?>
        {
            ["view"] = ExplorerOptions.ViewName(view), ["group"] = group, ["resource"] = resource, ["select"] = select
        };
        foreach (var name in ViewParameters)
            changes[name] = null;
        foreach (var (key, value) in extra ?? new Dictionary<string, object?>())
            changes[key] = value;
        cancelSearch();
        Navigate(changes);
    }

    public void OpenGroup(string group) => Go(ExplorerView.Overview, group: group, select: group);

    public void OpenResource(string id) => Go(ExplorerView.Overview, resource: id, select: id);

    public void Select(string key) => Set("select", key, replace: true);

    // Traces on the overview for a group, otherwise on the resource map, where every resource can be reached.
    public void Trace(string key, TraceMode mode, bool group, int? depth)
    {
        var extra = new Dictionary<string, object?> { ["trace"] = ExplorerOptions.TraceName(mode), ["depth"] = depth };
        Go(group ? ExplorerView.Overview : ExplorerView.ResourceMap, select: key, extra: extra);
    }
}
