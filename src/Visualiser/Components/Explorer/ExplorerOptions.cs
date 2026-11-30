namespace AzureArchitecture.Visualiser.Components.Explorer;

internal enum ExplorerView { Overview, ResourceMap, Inventory, Changes, Drift, Security, Resilience, Cleanup }

// Impact reaches everything that depends on a node, sends it data or receives its data. Dependencies reaches everything
// the node relies on. Neighbourhood follows relationships in either direction. TraceGraph holds the rules.
internal enum TraceMode { Off, Impact, Dependencies, Neighbourhood }

internal enum InventorySort { Name, Type, Group, Location, Source, Exposure, Cost, Dependents }

// Everything the address describes, so a view can be bookmarked, shared and retraced with Back and Forward.
internal sealed record ExplorerOptions
{
    public ExplorerView View { get; init; }
    public string? Group { get; init; }
    public string? Resource { get; init; }
    public string? Selection { get; init; }
    public string Query { get; init; } = "";
    public bool FlowOnly { get; init; }
    public bool ShowReferences { get; init; }
    public bool ShowDocumentation { get; init; } = true;
    public string? GroupBy { get; init; }
    public string? Compare { get; init; }
    public TraceMode Trace { get; init; }
    public int? Depth { get; init; }
    public bool ShowChildren { get; init; }
    public bool ExposedOnly { get; init; }
    // Role and policy assignments, budgets and diagnostic settings on the resource map.
    public bool ShowGovernance { get; init; }
    // Draws every card of a chart that has more than the card limit.
    public bool ShowAll { get; init; }
    public string? TypeFilter { get; init; }
    public string? LocationFilter { get; init; }
    public string? SubscriptionFilter { get; init; }
    public string? SourceFilter { get; init; }
    public InventorySort Sort { get; init; }
    public bool Descending { get; init; }

    public static ExplorerView ParseView(string? value) => value?.ToLowerInvariant() switch
    {
        "map" => ExplorerView.ResourceMap,
        "inventory" => ExplorerView.Inventory,
        "changes" => ExplorerView.Changes,
        "drift" => ExplorerView.Drift,
        "security" => ExplorerView.Security,
        "resilience" => ExplorerView.Resilience,
        "cleanup" => ExplorerView.Cleanup,
        _ => ExplorerView.Overview
    };

    public static string? ViewName(ExplorerView view) => view switch
    {
        ExplorerView.ResourceMap => "map",
        ExplorerView.Inventory => "inventory",
        ExplorerView.Changes => "changes",
        ExplorerView.Drift => "drift",
        ExplorerView.Security => "security",
        ExplorerView.Resilience => "resilience",
        ExplorerView.Cleanup => "cleanup",
        _ => null
    };

    public static TraceMode ParseTrace(string? value) => value?.ToLowerInvariant() switch
    {
        "impact" => TraceMode.Impact,
        "dependencies" => TraceMode.Dependencies,
        "near" => TraceMode.Neighbourhood,
        _ => TraceMode.Off
    };

    public static string? TraceName(TraceMode mode) => mode switch
    {
        TraceMode.Impact => "impact",
        TraceMode.Dependencies => "dependencies",
        TraceMode.Neighbourhood => "near",
        _ => null
    };

    public static InventorySort ParseSort(string? value) =>
        Enum.TryParse<InventorySort>(value, ignoreCase: true, out var sort) ? sort : InventorySort.Name;
}
