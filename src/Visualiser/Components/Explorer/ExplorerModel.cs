using System.Globalization;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Pages;

namespace AzureArchitecture.Visualiser.Components.Explorer;

internal sealed record TraceStep(MapNode Node, int Distance);

internal sealed record TraceResult(string Root, TraceMode Mode, int? Depth, TraceStep[] Reached, int Groups);

// What one address shows: the chart, the selection and its relationships, and the filtered inventory. A model
// is created for each address and state. The chart is laid out on first use and reused by the next model when
// only the selection changed.
internal sealed class ExplorerModel
{
    // A chart draws at most this many cards unless asked to show all, so a large estate stays quick to draw and read.
    public const int DefaultCardLimit = 250;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private MapLayout? layout;
    private TraceResult? trace;
    private int total;
    private Connection[]? inspected;
    private TopologyResource[]? inventory;

    public ExplorerModel(TopologyIndex index, ExplorerOptions requested, ExplorerModel? previous = null, int cardLimit = DefaultCardLimit)
    {
        Index = index;
        CardLimit = Math.Max(0, cardLimit);
        var options = requested with { GroupBy = index.GroupBy, Query = requested.Query.Trim() };
        if (options.View != ExplorerView.Overview)
            options = options with { Group = null, Resource = null };
        if (options.Resource is not null)
        {
            options = index.FindAny(options.Resource) is { } focused
                ? options with { Resource = focused.Id, Group = index.GroupKey(focused) }
                : Reset(options);
        }
        else if (options.Group is not null && !index.IsGroup(options.Group))
            options = Reset(options);
        Options = options;
        if (options.Selection is not null && SelectedNode is null)
            Options = options with { Selection = null };

        // A limited chart is laid out again when the selection is one of the cards it left off.
        if (previous is not null && ReferenceEquals(previous.Index, index) && Equals(previous.LayoutKey, LayoutKey) &&
            (previous.layout is not { } earlier || earlier.Cards.Length == previous.total || Selection is null ||
                earlier.Cards.Any(card => Ids.Equals(card.Node.Key, Selection))))
            (layout, trace, total) = (previous.layout, previous.trace, previous.total);

        static ExplorerOptions Reset(ExplorerOptions options) =>
            options with { View = ExplorerView.Overview, Group = null, Resource = null, Selection = null };
    }

    public TopologyIndex Index { get; }
    public ExplorerOptions Options { get; }
    public ExplorerView View => Options.View;
    public string? ScopeGroup => Options.Group;
    public string? ScopeResource => Options.Resource;
    public string? Selection => Options.Selection;
    public string Query => Options.Query;
    public bool IsChart => View is ExplorerView.Overview or ExplorerView.ResourceMap;
    public bool IsFullMap => View == ExplorerView.ResourceMap;
    // The overview without an open group or resource shows groups rather than resources.
    public bool GroupLevel => View == ExplorerView.Overview && ScopeGroup is null && ScopeResource is null;
    public bool Folded => IsFullMap && !Options.ShowChildren && Query.Length == 0 && !TracingChild;

    private bool TracingChild => Options.Trace != TraceMode.Off && Index.FindAny(Selection)?.ParentId is not null;

    // Governance resources stay off the resource map unless asked for, or traced from.
    public bool ShowGovernance => Options.ShowGovernance ||
        Options.Trace != TraceMode.Off && Index.FindAny(Selection) is { } selected && Index.IsGovernance(selected);

    private object LayoutKey => (View, ScopeGroup, ScopeResource, Query, Options.FlowOnly, Options.ShowReferences, Options.ShowChildren,
        Options.ExposedOnly, ShowGovernance, (Options.Trace, Options.Depth, Options.Trace == TraceMode.Off ? null : Selection),
        (Options.ShowAll, CardLimit));

    public int CardLimit { get; }

    // How many cards the chart would draw without the limit, and whether some were left off.
    public int TotalCards
    {
        get
        {
            _ = Layout;
            return total;
        }
    }

    public bool Limited => Layout.Cards.Length < TotalCards;

    public string Title => ScopeResource is not null ? Index.FindAny(ScopeResource)?.Name ?? "Resource"
        : ScopeGroup is not null ? Index.GroupTitle(ScopeGroup)
        : View switch
        {
            ExplorerView.ResourceMap => "Resource map",
            ExplorerView.Inventory => "Resource inventory",
            ExplorerView.Changes => "Changes",
            ExplorerView.Drift => "Documentation drift",
            ExplorerView.Security => "Security review",
            ExplorerView.Resilience => "Resilience",
            ExplorerView.Cleanup => "Cleanup",
            _ => "Azure topology"
        };

    public string Description => ScopeResource is not null ? "Composition, upstream dependencies and downstream data paths."
        : ScopeGroup is not null ? "Resources in this group and their connections across the topology."
        : View switch
        {
            ExplorerView.Inventory => "Browse resources and open their connections.",
            ExplorerView.ResourceMap => "Explore individual resources and their connections across all groups.",
            ExplorerView.Changes => "Resources, settings and Azure relationships added, removed or changed since an earlier capture.",
            ExplorerView.Drift => "Documented relationships compared with the captured Azure configuration.",
            ExplorerView.Security => "Network exposure and settings that weaken security, read from the captured configuration.",
            ExplorerView.Resilience => "Resources others depend on, and whether they survive the loss of an availability zone.",
            ExplorerView.Cleanup => "Resources that nothing uses, empty resource groups and Azure Advisor cost recommendations.",
            _ => Index.GroupBy is null ? "Explore resource groups, dependencies and data flows."
                : $"Explore resources grouped by their {Index.GroupBy} tag."
        };

    public MapLayout Layout
    {
        get
        {
            if (layout is null)
                (layout, trace, total) = Build();
            return layout;
        }
    }

    // The traced set for the current selection, or null when no trace is active.
    public TraceResult? Trace
    {
        get
        {
            _ = Layout;
            return trace;
        }
    }

    public MapNode? SelectedNode => Index.FindAny(Selection) is { } selected ? Index.ResourceNode(selected)
        : Index.IsGroup(Selection) ? Index.GroupNode(Selection!) : null;

    public Connection[] InspectedLinks => inspected ??= SelectedNode is not { } selected ? []
        : FilteredLinks().Where(link => InSelection(link.From, selected) || InSelection(link.To, selected))
            .OrderBy(link => link.Kind == ConnectionKind.DataFlow ? 0 : 1)
            .ThenBy(link => link.Channel, Ids).ToArray();

    // A trace runs on the resource map, or on the overview for a group.
    public bool CanTrace(MapNode node) => node.Mark != NodeMark.Removed &&
        (node.Resource is not null || node.Group is not null && View == ExplorerView.Overview && ScopeGroup is null);

    public IEnumerable<Connection> FilteredLinks() => Filter(Index.AzureLinks.Concat(Index.DocumentLinks));

    // Generic ARM references are hidden unless asked for, because they rarely describe an architectural link.
    private IEnumerable<Connection> Filter(IEnumerable<Connection> links)
    {
        if (!Options.ShowReferences)
            links = links.Where(link => link.Kind != ConnectionKind.Reference);
        // Observed calls carry data both ways, so they count as data flows here.
        return Options.FlowOnly ? links.Where(link => link.Kind == ConnectionKind.DataFlow || link.Source == EvidenceSource.Telemetry) : links;
    }

    public bool Matches(TopologyResource resource) =>
        (Query.Length == 0 || Contains(resource.Name) || Contains(resource.Type) || Contains(Index.GroupTitle(resource.Group)) ||
            resource.External && Contains(Index.GroupTitle(Index.GroupKey(resource))) ||
            resource.Tags?.Any(tag => Contains(tag.Value) || Contains($"{tag.Key}={tag.Value}")) == true) &&
        (!Options.ExposedOnly || Index.ExposureOf(resource) == Exposure.Public);

    private bool Contains(string value) => value.Contains(Query, StringComparison.OrdinalIgnoreCase);

    private bool InSelection(string id, MapNode selected) => selected.Group is not null
        ? Index.Find(id) is { } resource && Ids.Equals(Index.GroupKey(resource), selected.Group)
        : Ids.Equals(id, selected.Key) || id.StartsWith(selected.Key + "/", StringComparison.OrdinalIgnoreCase);

    private (MapLayout, TraceResult?, int) Build()
    {
        var (nodes, endpoint) = ScopeResource is not null && Index.FindAny(ScopeResource) is { } resource ? ResourceChart(resource)
            : ScopeGroup is not null ? GroupChart(ScopeGroup)
            : View == ExplorerView.ResourceMap ? FullChart() : Overview();
        var visible = nodes.DistinctBy(node => node.Key, Ids).ToArray();
        var edges = Edges(visible, endpoint);
        TraceResult? traced = null;
        if (TraceRoot(visible, endpoint) is { } root)
            (visible, edges, traced) = ApplyTrace(visible, edges, root);
        var count = visible.Length;
        if (CardLimit > 0 && !Options.ShowAll && visible.Length > CardLimit)
            (visible, edges) = Limit(visible, edges, traced, endpoint);
        return (MapLayout.Fit(visible, edges), traced, count);
    }

    // Keeps the selection, the opened resource and the trace root, then the nearest cards of a trace or otherwise
    // the most connected ones. Unlinked cards go first, because they add least to the picture.
    private (MapNode[], MapEdge[]) Limit(MapNode[] nodes, MapEdge[] edges, TraceResult? traced, Func<string, string?> endpoint)
    {
        var keys = nodes.Select(node => node.Key).ToHashSet(Ids);
        var pinned = new[] { Selection, ScopeResource, traced?.Root }.OfType<string>()
            .Select(key => keys.Contains(key) ? key : endpoint(key)).OfType<string>().ToHashSet(Ids);
        var degree = edges.SelectMany(edge => new[] { edge.From, edge.To }).GroupBy(key => key, Ids)
            .ToDictionary(group => group.Key, group => group.Count(), Ids);
        var distance = traced?.Reached.ToDictionary(step => step.Node.Key, step => step.Distance, Ids);
        var kept = nodes.OrderByDescending(node => pinned.Contains(node.Key))
            .ThenBy(node => distance?.GetValueOrDefault(node.Key) ?? 0)
            .ThenByDescending(node => degree.GetValueOrDefault(node.Key))
            .ThenBy(node => node.Name, Ids).ThenBy(node => node.Key, Ids)
            .Take(CardLimit).Select(node => node.Key).ToHashSet(Ids);
        return (nodes.Where(node => kept.Contains(node.Key)).ToArray(),
            edges.Where(edge => kept.Contains(edge.From) && kept.Contains(edge.To)).ToArray());
    }

    private MapEdge[] Edges(MapNode[] nodes, Func<string, string?> endpoint)
    {
        var keys = nodes.Select(node => node.Key).ToHashSet(Ids);
        var links = FilteredLinks().Select(link => (Link: link, Removed: false));
        // Relationships removed since the compared capture are drawn between the cards that remain.
        if (Index.Diff is not null && !GroupLevel)
            links = links.Concat(Filter(Index.RemovedLinks).Select(link => (Link: link, Removed: true)));
        return links.Select(entry => (From: endpoint(entry.Link.From), To: endpoint(entry.Link.To), entry.Link, entry.Removed))
            .Where(entry => entry.From is not null && entry.To is not null && !Ids.Equals(entry.From, entry.To) &&
                keys.Contains(entry.From) && keys.Contains(entry.To))
            .GroupBy(entry => (entry.From!.ToUpperInvariant(), entry.To!.ToUpperInvariant(), entry.Link.Source, entry.Link.Kind, entry.Removed))
            .Select(group => new MapEdge(group.First().From!, group.First().To!, group.Select(entry => entry.Link).ToArray(), group.Key.Removed))
            .ToArray();
    }

    // Child resources are folded into their topmost parent unless asked for or searched, so a large estate stays readable.
    private (IEnumerable<MapNode>, Func<string, string?>) FullChart()
    {
        var candidates = Index.Diff is null ? Index.Resources : Index.Resources.Concat(Index.Ghosts);
        var showGovernance = ShowGovernance;
        var traceTarget = TracingChild ? Selection : null;
        var nodes = candidates
            .Where(resource => showGovernance || !Index.IsGovernance(resource))
            .Where(resource => Ids.Equals(resource.Id, traceTarget) || Matches(resource) ||
                Folded && Options.ExposedOnly && Index.HasExposedChild(resource.Id))
            .Where(resource => !Folded || Index.FindAny(resource.ParentId) is null)
            .OrderBy(Index.GroupKey, Ids).ThenBy(resource => resource.Id, Ids)
            .Select(resource => Index.ResourceNode(resource) is var node && Folded && !node.Exposed && Index.HasExposedChild(resource.Id)
                ? node with { Exposed = true } : node);
        // A hidden governance resource takes its links with it, even when it is folded into another resource.
        return (nodes, id => !showGovernance && Index.FindAny(id) is { } resource && Index.IsGovernance(resource) ? null
            : Folded ? Index.RootOf(id) : id);
    }

    private (IEnumerable<MapNode>, Func<string, string?>) Overview()
    {
        var keys = Index.GroupKeys.Concat(Index.Resources.Where(resource => resource.External).Select(Index.GroupKey)).Distinct(Ids).ToList();
        if (Query.Length > 0 || Options.ExposedOnly)
        {
            var matchingGroups = Index.Resources.Where(Matches).Select(Index.GroupKey).ToHashSet(Ids);
            keys = keys.Where(key => Query.Length > 0 && !Options.ExposedOnly && Contains(Index.GroupTitle(key)) || matchingGroups.Contains(key))
                .ToList();
        }

        var groupLinks = FilteredLinks().Select(link => (From: Index.FindAny(link.From), To: Index.FindAny(link.To)))
            .Where(link => link.From is not null && link.To is not null)
            .Select(link => (From: Index.GroupKey(link.From!), To: Index.GroupKey(link.To!))).ToArray();
        var crossGroup = groupLinks.Where(link => !Ids.Equals(link.From, link.To)).ToArray();
        var crossSources = crossGroup.Select(link => link.From).ToHashSet(Ids);
        var crossTargets = crossGroup.Select(link => link.To).ToHashSet(Ids);
        var linkGroups = groupLinks.SelectMany(link => new[] { link.From, link.To }).ToHashSet(Ids);
        var nodes = keys.Select(Index.GroupNode)
            .OrderBy(node => crossSources.Contains(node.Key) ? 0 : crossTargets.Contains(node.Key) ? 1 : 2)
            .ThenByDescending(node => linkGroups.Contains(node.Key)).ThenBy(node => node.Name, Ids);
        return (nodes, id => Index.FindAny(id) is { } resource ? Index.GroupKey(resource) : null);
    }

    private (IEnumerable<MapNode>, Func<string, string?>) GroupChart(string group)
    {
        var members = Index.GroupMembers[group].Concat(Index.Ghosts.Where(ghost => Ids.Equals(Index.GroupKey(ghost), group))).ToArray();
        var partition = members.ToDictionary(resource => resource.Id, resource => AncestorInGroup(resource, group).Id, Ids);
        var roots = members.Where(resource => Ids.Equals(partition[resource.Id], resource.Id));
        var related = Edgeable().Where(link => partition.ContainsKey(link.From) || partition.ContainsKey(link.To))
            .SelectMany(link => new[] { link.From, link.To }).Where(id => !partition.ContainsKey(id))
            .Distinct(Ids).Select(Index.FindAny).OfType<TopologyResource>();
        var matchedRoots = members.Where(Matches).Select(resource => partition[resource.Id]).ToHashSet(Ids);
        var exposedRoots = members.Where(resource => Index.ExposureOf(resource) == Exposure.Public)
            .Select(resource => partition[resource.Id]).ToHashSet(Ids);
        var nodes = roots.Where(resource => matchedRoots.Contains(resource.Id))
            .OrderBy(resource => resource.Name, Ids).Concat(related.Where(Matches).OrderBy(resource => resource.Name, Ids));
        return (nodes.Select(Index.ResourceNode).Select(node => node.Mark != NodeMark.Removed && exposedRoots.Contains(node.Key)
            ? node with { Exposed = true } : node), id => partition.GetValueOrDefault(id, id));
    }

    private (IEnumerable<MapNode>, Func<string, string?>) ResourceChart(TopologyResource root)
    {
        var prefix = root.Id + "/";
        var candidates = Index.Diff is null ? Index.Resources : Index.Resources.Concat(Index.Ghosts);
        var children = candidates.Where(resource => resource.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = children.Select(resource => resource.Id).Append(root.Id).ToHashSet(Ids);
        var partition = children.ToDictionary(resource => resource.Id, resource =>
        {
            var cursor = resource;
            while (Index.FindAny(cursor.ParentId) is { } parent && !Ids.Equals(parent.Id, root.Id) && ids.Contains(parent.Id))
                cursor = parent;
            return cursor.Id;
        }, Ids);
        partition.Add(root.Id, root.Id);
        var immediate = children.Where(resource => Ids.Equals(partition[resource.Id], resource.Id));
        var related = Edgeable().Where(link => ids.Contains(link.From) || ids.Contains(link.To))
            .SelectMany(link => new[] { link.From, link.To }).Where(id => !ids.Contains(id))
            .Distinct(Ids).Select(Index.FindAny).OfType<TopologyResource>();
        var matchedChildren = children.Where(Matches).Select(resource => partition[resource.Id]).ToHashSet(Ids);
        var nodes = new[] { root }.Concat(immediate.Where(resource => matchedChildren.Contains(resource.Id))
                .OrderBy(resource => resource.Name, Ids))
            .Concat(related.Where(Matches).OrderBy(resource => resource.Name, Ids));
        return (nodes.Select(Index.ResourceNode), id => partition.GetValueOrDefault(id, id));
    }

    // Links that place peers on a group or resource chart, including links removed since the compared capture.
    private IEnumerable<Connection> Edgeable() => Index.Diff is null ? FilteredLinks() : FilteredLinks().Concat(Filter(Index.RemovedLinks));

    private TopologyResource AncestorInGroup(TopologyResource resource, string group)
    {
        while (Index.FindAny(resource.ParentId) is { } parent && Ids.Equals(Index.GroupKey(parent), group))
            resource = parent;
        return resource;
    }

    private string? TraceRoot(MapNode[] nodes, Func<string, string?> endpoint)
    {
        if (Options.Trace == TraceMode.Off || Selection is null)
            return null;
        var keys = nodes.Select(node => node.Key).ToHashSet(Ids);
        var key = keys.Contains(Selection) ? Selection : endpoint(Selection);
        return key is not null && keys.Contains(key) ? nodes.First(node => Ids.Equals(node.Key, key)).Key : null;
    }

    private (MapNode[] Nodes, MapEdge[] Edges, TraceResult Trace) ApplyTrace(MapNode[] nodes, MapEdge[] edges, string root)
    {
        var current = edges.Where(edge => !edge.Removed).ToArray();
        var distance = new TraceGraph(current.Select(edge => (edge.From, edge.To, TraceGraph.Classify(edge.Links, Index.FindAny))))
            .Distances(root, Options.Trace, Options.Depth);
        var reached = nodes.Where(node => distance.ContainsKey(node.Key)).ToArray();
        var kept = current.Where(edge => distance.ContainsKey(edge.From) && distance.ContainsKey(edge.To)).ToArray();
        var steps = reached.Where(node => !Ids.Equals(node.Key, root))
            .Select(node => new TraceStep(node, distance[node.Key])).OrderBy(step => step.Distance).ThenBy(step => step.Node.Name, Ids).ToArray();
        var groups = steps.Select(step => step.Node.Resource is { } resource ? Index.GroupKey(resource) : step.Node.Key).Distinct(Ids).Count();
        return (reached, kept, new TraceResult(root, Options.Trace, Options.Depth, steps, groups));
    }

    // The inventory after search, exposure and column filters, in the chosen order.
    public TopologyResource[] InventoryResources => inventory ??= SortInventory(Index.Resources.Where(Matches).Where(resource =>
        (Options.TypeFilter is null || Ids.Equals(resource.Type, Options.TypeFilter)) &&
        (Options.LocationFilter is null || Ids.Equals(resource.Location, Options.LocationFilter)) &&
        (Options.SubscriptionFilter is null || Ids.Equals(resource.SubscriptionId, Options.SubscriptionFilter)) &&
        (Options.SourceFilter is null || Index.ResourceSource(resource) == Options.SourceFilter)));

    public bool InventorySortDescending => Options.Descending ^ (Options.Sort is InventorySort.Exposure or InventorySort.Cost or InventorySort.Dependents);

    private TopologyResource[] SortInventory(IEnumerable<TopologyResource> resources)
    {
        IComparable Key(TopologyResource resource) => Options.Sort switch
        {
            InventorySort.Type => resource.Type.ToUpperInvariant(),
            InventorySort.Group => Index.GroupTitle(Index.GroupKey(resource)).ToUpperInvariant(),
            InventorySort.Location => resource.Location.ToUpperInvariant(),
            InventorySort.Source => Index.ResourceSource(resource),
            InventorySort.Exposure => -(int)Index.ExposureOf(resource),
            InventorySort.Cost => -(Index.OwnCostAmount(resource.Id) ?? -1m),
            InventorySort.Dependents => -(Index.IsRoot(resource.Id) ? Index.Dependents(resource.Id) : -1),
            _ => resource.Name.ToUpperInvariant()
        };
        var ordered = Options.Descending ? resources.OrderByDescending(Key) : resources.OrderBy(Key);
        return ordered.ThenBy(resource => resource.Name, Ids).ThenBy(resource => resource.Id, Ids).ToArray();
    }

    public string[] TypeValues => Index.Resources.Select(resource => resource.Type).Distinct(Ids).Order(Ids).ToArray();
    public string[] LocationValues => Index.Resources.Select(resource => resource.Location).Where(location => location.Length > 0)
        .Distinct(Ids).Order(Ids).ToArray();
    public string[] SourceValues => Index.Resources.Select(Index.ResourceSource).Distinct().Order(StringComparer.Ordinal).ToArray();

    public IEnumerable<string[]> InventoryRows() =>
        new[]
            {
                new[] { "Name", "Type", "Group", "Location", "Subscription", "Source", "Tags", "ID", "Exposure", "Zone resilience", "Dependents", "Cost", "Currency" }
            }
            .Concat(InventoryResources.Select(resource =>
            {
                var costs = Index.OwnCostTotals(resource.Id);
                return new[]
                {
                    resource.Name, resource.Type, Index.GroupTitle(Index.GroupKey(resource)), resource.Location,
                    resource.SubscriptionId.Length > 0 ? Index.SubscriptionName(resource.SubscriptionId) : "",
                    Index.ResourceSource(resource), resource.Tags?.ToString() ?? "", resource.Id,
                    resource.External ? "" : Index.ExposureOf(resource).ToString(),
                    resource.External ? "" : Labels.Resilience(Index.ResilienceOf(resource).Level),
                    Index.IsRoot(resource.Id) ? Index.Dependents(resource.Id).ToString(CultureInfo.InvariantCulture) : "",
                    costs?.Values.Sum().ToString("0.00", CultureInfo.InvariantCulture) ?? "",
                    costs is null ? "" : string.Join(" ", costs.Keys)
                };
            }));
}
