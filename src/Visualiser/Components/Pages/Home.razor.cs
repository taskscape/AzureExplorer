using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;

namespace AzureArchitecture.Visualiser.Components.Pages;

public partial class Home
{
    private const string SubscriptionScope = "Subscription scope";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly CancellationTokenSource lifetime = new();
    private IReadOnlyDictionary<string, TopologyResource> byId = new Dictionary<string, TopologyResource>(Ids);
    private IReadOnlyDictionary<string, int> populatedGroups = new Dictionary<string, int>(Ids);
    private IReadOnlyDictionary<string, DocumentGroup> documentGroups = new Dictionary<string, DocumentGroup>(Ids);
    private IReadOnlyDictionary<string, DocumentResource> documentResources = new Dictionary<string, DocumentResource>(Ids);
    private TopologyResource[] Resources { get; set; } = [];
    private ResourceGroup[] Groups { get; set; } = [];
    private Connection[] AzureLinks { get; set; } = [];
    private MapState State { get; set; } = MapState.Empty;
    private string? ScopeGroup { get; set; }
    private string? ScopeResource { get; set; }
    private string? Selection { get; set; }
    private string Query { get; set; } = "";
    private bool FlowOnly { get; set; }
    private bool ShowDocumentation { get; set; } = true;
    private ExplorerView View { get; set; }
    private bool Inventory => View == ExplorerView.Inventory;
    private double Zoom { get; set; } = 1;
    private int GroupCount => Groups.Count(group => !Same(group.Name, SubscriptionScope));
    private int RelationshipCount => AzureLinks.Length + (ShowDocumentation ? State.Documentation.Links.Length : 0);
    private bool HasTopology => State.Snapshot is not null || Groups.Length > 0;

    private string Title => ScopeResource is not null ? Find(ScopeResource)?.Name ?? "Resource"
        : ScopeGroup is not null ? GroupTitle(ScopeGroup)
        : View == ExplorerView.ResourceMap ? "Resource map" : Inventory ? "Resource inventory" : "Azure topology";
    private string Description => ScopeResource is not null ? "Composition, upstream dependencies and downstream data paths."
        : ScopeGroup is not null ? "Resources in this group and their connections across the topology."
        : Inventory ? "Browse resources and open their connections."
        : View == ExplorerView.ResourceMap ? "Explore individual resources and their connections across all groups."
        : "Explore resource groups, dependencies and data flows.";
    private bool Busy => State.Capturing || State.Analysing;
    private string RefreshLabel => State.Capturing ? "Refreshing Azure…" : "Refresh Azure";
    private string AnalyseLabel => State.Analysing ? "Analysing documents…" : "Analyse documents";
    private string SnapshotStatus => State.Capturing ? "Refreshing Azure" : State.Snapshot is null ? "Waiting for snapshot"
        : State.SnapshotNotice is null ? "Watching snapshot" : "Showing last capture";

    private string DocumentationStatus => State.Analysing ? "Extracting groups, resources and relationships with OpenAI…"
        : State.Documents.Length == 0 ? "Add architecture files to the configured documentation folder."
        : !TopologyService.ApiConfigured ? "Set OPENAI_API_KEY to enable document analysis."
        : State.Analysed ? $"{State.Documentation.Groups.Length} external group(s), " +
            $"{State.Documentation.Resources.Length} external resource(s) and {State.Documentation.Links.Length} relationship(s) " +
            (ShowDocumentation ? "in the current map." : "available when documentation is shown.")
        : "Analyse the current files to add documented topology.";

    protected override void OnInitialized()
    {
        ReadState();
        _ = WatchAsync(lifetime.Token);
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!ReferenceEquals(State, TopologyService.Current))
                    await InvokeAsync(() =>
                    {
                        ReadState();
                        StateHasChanged();
                    });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ReadState()
    {
        State = TopologyService.Current;
        var overlay = ShowDocumentation ? State.Documentation : DocumentTopology.Empty;
        documentGroups = overlay.Groups.ToDictionary(group => group.Key, Ids);
        documentResources = overlay.Resources.ToDictionary(entry => entry.Resource.Id, Ids);
        var snapshotResources = State.Snapshot?.Resources ?? [];
        Resources = snapshotResources.Select(resource =>
                documentResources.GetValueOrDefault(resource.Id)?.Resource ?? resource)
            .Concat(overlay.Resources.Select(entry => entry.Resource))
            .DistinctBy(resource => resource.Id, Ids).ToArray();
        AzureLinks = State.Snapshot?.Connections.Where(link => link.Source == EvidenceSource.Azure).ToArray() ?? [];
        byId = Resources.ToDictionary(resource => resource.Id, Ids);
        var groupDefinitions = State.Snapshot?.Groups ?? [];
        var navigable = Resources.Where(resource => !resource.External || documentResources.ContainsKey(resource.Id)).ToArray();
        populatedGroups = navigable.GroupBy(GroupKey, Ids).ToDictionary(group => group.Key, group => group.Count(), Ids);
        Groups = groupDefinitions.Where(group => populatedGroups.ContainsKey(group.Name)).Concat(navigable
                .Select(resource => new ResourceGroup(GroupKey(resource), resource.Location)))
            .Concat(overlay.Groups.Select(group => new ResourceGroup(group.Key, "")))
            .DistinctBy(group => group.Name, Ids).OrderBy(group => GroupTitle(group.Name), Ids).ToArray();

        if (ScopeResource is not null)
        {
            if (Find(ScopeResource) is { } focused)
                ScopeGroup = GroupKey(focused);
            else
                ShowOverview();
        }
        else if (ScopeGroup is not null && Groups.All(group => !Same(group.Name, ScopeGroup)) &&
            Resources.All(resource => !Same(GroupKey(resource), ScopeGroup)))
            ShowOverview();
        if (Selection is not null && SelectedNode is null)
            Selection = null;
    }

    private void SetDocumentation(bool visible)
    {
        ShowDocumentation = visible;
        ReadState();
    }

    private Task RefreshAzure() => Track(TopologyService.RefreshAzureAsync(lifetime.Token));

    private Task AnalyseDocuments() => Track(TopologyService.AnalyseDocumentsAsync(lifetime.Token));

    private async Task Track(Task work)
    {
        ReadState();
        await work;
        ReadState();
    }

    private MapLayout Layout => ScopeResource is not null && Find(ScopeResource) is { } resource
        ? BuildResourceMap(resource)
        : ScopeGroup is not null ? BuildGroupMap(ScopeGroup)
        : View == ExplorerView.ResourceMap ? BuildFullMap() : BuildOverview();

    private MapLayout BuildFullMap()
    {
        var nodes = Resources.Where(Matches).OrderBy(GroupKey, Ids).ThenBy(resource => resource.Id, Ids)
            .Select(ResourceNode);
        return Project(nodes, id => id);
    }

    private MapLayout BuildOverview()
    {
        var nodes = Groups.Select(GroupNode).ToList();
        foreach (var group in Resources.Where(resource => resource.External).GroupBy(GroupKey, Ids))
        {
            if (nodes.All(node => !Same(node.Key, group.Key)))
                nodes.Add(GroupNode(new ResourceGroup(group.Key, "")));
        }

        if (!string.IsNullOrWhiteSpace(Query))
        {
            var matchingGroups = Resources.Where(Matches).Select(GroupKey).ToHashSet(Ids);
            nodes = nodes.Where(node => Contains(node.Name) || matchingGroups.Contains(node.Key)).ToList();
        }

        var groupLinks = FilteredLinks().Select(link => (From: Find(link.From), To: Find(link.To)))
            .Where(link => link.From is not null && link.To is not null)
            .Select(link => (From: GroupKey(link.From!), To: GroupKey(link.To!))).ToArray();
        var crossGroup = groupLinks.Where(link => !Same(link.From, link.To)).ToArray();
        var crossSources = crossGroup.Select(link => link.From).ToHashSet(Ids);
        var crossTargets = crossGroup.Select(link => link.To).ToHashSet(Ids);
        var linkGroups = groupLinks.SelectMany(link => new[] { link.From, link.To }).ToHashSet(Ids);
        return Project(nodes.OrderBy(node => crossSources.Contains(node.Key) ? 0 : crossTargets.Contains(node.Key) ? 1 : 2)
            .ThenByDescending(node => linkGroups.Contains(node.Key)).ThenBy(node => node.Name, Ids),
            endpoint => Find(endpoint) is { } resource ? GroupKey(resource) : null);
    }

    private MapLayout BuildGroupMap(string group)
    {
        var members = Resources.Where(resource => Same(GroupKey(resource), group)).ToArray();
        var partition = members.ToDictionary(resource => resource.Id,
            resource => AncestorInGroup(resource, group).Id, Ids);
        var roots = members.Where(resource => Same(partition[resource.Id], resource.Id));
        var related = FilteredLinks().Where(link => partition.ContainsKey(link.From) || partition.ContainsKey(link.To))
            .SelectMany(link => new[] { link.From, link.To }).Where(id => !partition.ContainsKey(id))
            .Distinct(Ids).Select(Find).OfType<TopologyResource>();
        var matchedRoots = members.Where(Matches).Select(resource => partition[resource.Id]).ToHashSet(Ids);
        var nodes = roots.Where(resource => matchedRoots.Contains(resource.Id))
            .OrderBy(resource => resource.Name, Ids).Concat(related.Where(Matches).OrderBy(resource => resource.Name, Ids));
        return Project(nodes.Select(ResourceNode), endpoint => partition.GetValueOrDefault(endpoint, endpoint));
    }

    private MapLayout BuildResourceMap(TopologyResource root)
    {
        var prefix = root.Id + "/";
        var children = Resources.Where(resource => resource.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = children.Select(resource => resource.Id).Append(root.Id).ToHashSet(Ids);
        var partition = children.ToDictionary(resource => resource.Id, resource =>
        {
            var cursor = resource;
            while (Find(cursor.ParentId) is { } parent && !Same(parent.Id, root.Id) && ids.Contains(parent.Id))
                cursor = parent;
            return cursor.Id;
        }, Ids);
        partition.Add(root.Id, root.Id);
        var immediate = children.Where(resource => Same(partition[resource.Id], resource.Id));
        var related = FilteredLinks().Where(link => ids.Contains(link.From) || ids.Contains(link.To))
            .SelectMany(link => new[] { link.From, link.To }).Where(id => !ids.Contains(id))
            .Distinct(Ids).Select(Find).OfType<TopologyResource>();
        var matchedChildren = children.Where(Matches).Select(resource => partition[resource.Id]).ToHashSet(Ids);
        var nodes = new[] { root }.Concat(immediate.Where(resource => matchedChildren.Contains(resource.Id))
                .OrderBy(resource => resource.Name, Ids))
            .Concat(related.Where(Matches).OrderBy(resource => resource.Name, Ids));
        return Project(nodes.Select(ResourceNode), endpoint => partition.GetValueOrDefault(endpoint, endpoint));
    }

    private MapLayout Project(IEnumerable<MapNode> nodes, Func<string, string?> endpoint)
    {
        var visible = nodes.ToArray();
        var keys = visible.Select(node => node.Key).ToHashSet(Ids);
        var links = FilteredLinks().Select(link => (From: endpoint(link.From), To: endpoint(link.To), Link: link))
            .Where(entry => entry.From is not null && entry.To is not null && keys.Contains(entry.From) && keys.Contains(entry.To))
            .GroupBy(entry => (entry.From!.ToUpperInvariant(), entry.To!.ToUpperInvariant(),
                entry.Link.Source, entry.Link.Kind))
            .Select(group => new MapEdge(group.First().From!, group.First().To!, group.Select(entry => entry.Link).ToArray()))
            .ToArray();
        return new MapLayout(visible, links);
    }

    private TopologyResource AncestorInGroup(TopologyResource resource, string group)
    {
        while (Find(resource.ParentId) is { } parent && Same(GroupKey(parent), group))
            resource = parent;
        return resource;
    }

    private MapNode? SelectedNode =>
        Find(Selection) is { } selected ? ResourceNode(selected)
        : Selection is null ? null
        : Groups.FirstOrDefault(group => Same(group.Name, Selection)) is { } group ? GroupNode(group)
        : Resources.Any(resource => resource.External && Same(GroupKey(resource), Selection))
            ? GroupNode(new ResourceGroup(Selection, "")) : null;

    private Connection[] InspectedLinks
    {
        get
        {
            if (SelectedNode is not { } selected)
                return [];
            return FilteredLinks().Where(link => InSelection(link.From, selected) || InSelection(link.To, selected))
                .OrderBy(link => link.Kind == ConnectionKind.DataFlow ? 0 : 1)
                .ThenBy(link => link.Channel, Ids).ToArray();
        }
    }

    private bool InSelection(string id, MapNode selected) => selected.Group is not null
        ? Find(id) is { } resource && Same(GroupKey(resource), selected.Group)
        : Same(id, selected.Key) || id.StartsWith(selected.Key + "/", StringComparison.OrdinalIgnoreCase);

    private MapNode GroupNode(ResourceGroup group)
    {
        var count = Resources.Count(resource => Same(GroupKey(resource), group.Name));
        var total = $"{count} {(count == 1 ? "resource" : "resources")}";
        if (documentGroups.GetValueOrDefault(group.Name) is { } documented)
        {
            var scope = Guid.TryParse(documented.Scope, out _) ? $"Subscription {documented.Scope}" : documented.Scope;
            return new MapNode(group.Name, documented.Name, scope.Length == 0 ? "Documented systems" : scope,
                "groups", "External group", total, Group: group.Name);
        }

        var subscription = Same(group.Name, SubscriptionScope);
        return new MapNode(group.Name, GroupTitle(group.Name),
            subscription ? "Subscription-level resources" : group.Location.Length == 0 ? "Azure scope" : group.Location,
            "groups", subscription ? "Subscription scope" : "Resource group",
            total, Group: group.Name);
    }

    private MapNode ResourceNode(TopologyResource resource)
    {
        var children = Resources.Count(candidate => Same(candidate.ParentId, resource.Id));
        var documented = documentResources.ContainsKey(resource.Id);
        return new MapNode(resource.Id, resource.Name, resource.Service, ResourceIcon.For(resource.Type),
            documented ? "Documented external" : resource.External ? "Referenced" :
                Find(resource.ParentId) is not null ? "Child resource" : GroupTitle(GroupKey(resource)),
            children == 0 ? "" : $"{children} {(children == 1 ? "child" : "children")}", resource);
    }

    private DocumentEvidence? NodeEvidence(MapNode node) => node.Group is { } group
        ? documentGroups.GetValueOrDefault(group)?.Evidence
        : documentResources.GetValueOrDefault(node.Key)?.Evidence;

    private string ResourceSource(TopologyResource resource) => documentResources.ContainsKey(resource.Id)
        ? "Documentation (external)" : resource.External ? "Azure reference" : "Azure inventory";

    private IEnumerable<Connection> FilteredLinks()
    {
        var links = ShowDocumentation ? AzureLinks.Concat(State.Documentation.Links) : AzureLinks;
        return FlowOnly ? links.Where(link => link.Kind == ConnectionKind.DataFlow) : links;
    }

    private bool Matches(TopologyResource resource) => Contains(resource.Name) || Contains(resource.Type) ||
        Contains(GroupTitle(resource.Group)) || (resource.External && Contains(GroupTitle(GroupKey(resource))));
    private bool Contains(string value) => value.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase);
    private TopologyResource? Find(string? id) => id is not null ? byId.GetValueOrDefault(id) : null;
    private static bool Same(string? left, string? right) => Ids.Equals(left, right);
    private string GroupKey(TopologyResource resource)
    {
        if (documentResources.ContainsKey(resource.Id))
            return resource.Group;
        if (resource.External && State.Snapshot is { } snapshot &&
            !resource.Id.StartsWith("/subscriptions/" + snapshot.SubscriptionId + "/", StringComparison.OrdinalIgnoreCase))
            return "External subscription";
        return resource.Group.Length > 0 ? resource.Group : SubscriptionScope;
    }

    private string GroupTitle(string group) => documentGroups.GetValueOrDefault(group)?.Name ??
        (group.Length == 0 ? SubscriptionScope : group);
    private static string KindLabel(Connection link) => link.Kind switch
    {
        ConnectionKind.DataFlow => link.Source == EvidenceSource.Documentation ? "Documented flow" : "Configured data path",
        ConnectionKind.Dependency => link.Source == EvidenceSource.Documentation ? "Documented dependency" : "Azure dependency",
        _ => "ARM reference"
    };

    private void ShowOverview()
    {
        View = ExplorerView.Overview;
        ScopeGroup = ScopeResource = Selection = null;
        Query = "";
    }

    private void ShowInventory()
    {
        ShowOverview();
        View = ExplorerView.Inventory;
    }

    private void ShowResourceMap()
    {
        ShowOverview();
        View = ExplorerView.ResourceMap;
    }

    private void OpenGroup(string group)
    {
        View = ExplorerView.Overview;
        ScopeGroup = Selection = group;
        ScopeResource = null;
        Query = "";
    }

    private void OpenResource(string id)
    {
        if (Find(id) is not { } resource)
            return;
        View = ExplorerView.Overview;
        ScopeGroup = GroupKey(resource);
        ScopeResource = Selection = resource.Id;
        Query = "";
    }

    private void OpenNode(MapNode node)
    {
        if (node.Group is not null)
            OpenGroup(node.Group);
        else if (node.Resource is { } resource)
            OpenResource(resource.Id);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private enum ExplorerView { Overview, ResourceMap, Inventory }
}
