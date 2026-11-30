using System.Text;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace AzureArchitecture.Visualiser.Components.Pages;

public partial class Home
{
    private const string ExternalSubscription = "External subscription";
    private const string TagPrefix = "tag:";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static readonly IReadOnlyDictionary<string, object?> NoChange = new Dictionary<string, object?>();
    private readonly CancellationTokenSource lifetime = new();

    // The view is described by the address, so it can be bookmarked, shared and navigated with Back and Forward.
    [SupplyParameterFromQuery(Name = "view")] public string? ViewParameter { get; set; }
    [SupplyParameterFromQuery(Name = "group")] public string? GroupParameter { get; set; }
    [SupplyParameterFromQuery(Name = "resource")] public string? ResourceParameter { get; set; }
    [SupplyParameterFromQuery(Name = "select")] public string? SelectParameter { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? QueryParameter { get; set; }
    [SupplyParameterFromQuery(Name = "flow")] public bool? FlowParameter { get; set; }
    [SupplyParameterFromQuery(Name = "refs")] public bool? ReferencesParameter { get; set; }
    [SupplyParameterFromQuery(Name = "docs")] public bool? DocumentationParameter { get; set; }
    [SupplyParameterFromQuery(Name = "by")] public string? GroupByParameter { get; set; }
    [SupplyParameterFromQuery(Name = "compare")] public string? CompareParameter { get; set; }

    // Indexes are rebuilt once per state change instead of once per card on every render.
    private Dictionary<string, TopologyResource> byId = new(Ids);
    private Dictionary<string, string> groupOf = new(Ids);
    private Dictionary<string, int> childCounts = new(Ids);
    private Dictionary<string, int> groupCounts = new(Ids);
    private Dictionary<string, int> populatedGroups = new(Ids);
    private Dictionary<string, string> groupLocations = new(Ids);
    private Dictionary<string, TagSet> groupTags = new(Ids);
    private ILookup<string, TopologyResource> groupMembers = Array.Empty<TopologyResource>().ToLookup(resource => resource.Id);
    private Dictionary<string, DocumentGroup> documentGroups = new(Ids);
    private Dictionary<string, DocumentResource> documentResources = new(Ids);
    private TopologyResource[] Resources { get; set; } = [];
    private string[] GroupKeys { get; set; } = [];
    private string[] TagKeys { get; set; } = [];
    private Connection[] AzureLinks { get; set; } = [];
    private MapState State { get; set; } = MapState.Empty;
    private int version;

    private ExplorerView View { get; set; }
    private string? ScopeGroup { get; set; }
    private string? ScopeResource { get; set; }
    private string? Selection { get; set; }
    private string Query { get; set; } = "";
    private bool FlowOnly { get; set; }
    private bool ShowReferences { get; set; }
    private bool ShowDocumentation { get; set; } = true;
    private string? GroupBy { get; set; }
    private string? CompareName { get; set; }
    private double Zoom { get; set; } = 1;

    private string searchText = "";
    private CancellationTokenSource? searchDelay;
    private string? baselineName;
    private AzureSnapshot? baseline;
    private SnapshotDiff? diff;
    private HashSet<string> addedIds = new(Ids);
    private (AzureSnapshot Snapshot, string Fingerprint)? currentFingerprint;
    private MapLayout? layout;
    private object? layoutKey;
    private Connection[]? inspected;
    private object? inspectedKey;

    private bool Inventory => View == ExplorerView.Inventory;
    private bool Changes => View == ExplorerView.Changes;
    private bool MultipleSubscriptions => State.Snapshot?.Subscriptions.Length > 1;
    private int GroupCount => GroupKeys.Count(key => !IsSubscriptionScope(key));
    private int RelationshipCount => AzureLinks.Length + (ShowDocumentation ? State.Documentation.Links.Length : 0);
    private bool HasTopology => State.Snapshot is not null || GroupKeys.Length > 0;
    private bool Busy => State.Capturing || State.Analysing;

    private string Title => ScopeResource is not null ? Find(ScopeResource)?.Name ?? "Resource"
        : ScopeGroup is not null ? GroupTitle(ScopeGroup)
        : View switch
        {
            ExplorerView.ResourceMap => "Resource map",
            ExplorerView.Inventory => "Resource inventory",
            ExplorerView.Changes => "Changes",
            _ => "Azure topology"
        };
    private string Description => ScopeResource is not null ? "Composition, upstream dependencies and downstream data paths."
        : ScopeGroup is not null ? "Resources in this group and their connections across the topology."
        : View switch
        {
            ExplorerView.Inventory => "Browse resources and open their connections.",
            ExplorerView.ResourceMap => "Explore individual resources and their connections across all groups.",
            ExplorerView.Changes => "Resources and Azure relationships added, removed or changed since an earlier capture.",
            _ => GroupBy is null ? "Explore resource groups, dependencies and data flows." : $"Explore resources grouped by their {GroupBy} tag."
        };
    private string RefreshLabel => State.Capturing ? "Refreshing Azure…" : "Refresh Azure";
    private string AnalyseLabel => State.Analysing ? "Analysing documents…" : "Analyse documents";
    private string SnapshotStatus => State.Capturing ? "Refreshing Azure" : State.Snapshot is null ? "Waiting for snapshot"
        : State.SnapshotNotice is null ? "Watching snapshot" : "Showing last capture";

    private string DocumentationStatus => State.Analysing ? "Extracting groups, resources and relationships with OpenAI…"
        : State.Documents.Length == 0 ? "Add architecture files to the configured documentation folder."
        : !TopologyService.ApiConfigured ? TopologyService.AnalysisHint
        : State.Analysed ? $"{State.Documentation.Groups.Length} external group(s), " +
            $"{State.Documentation.Resources.Length} external resource(s) and {State.Documentation.Links.Length} relationship(s) " +
            (ShowDocumentation ? "in the current map." : "available when documentation is shown.")
        : "Analyse the current files to add documented topology.";

    protected override void OnInitialized() => _ = WatchAsync(lifetime.Token);

    protected override async Task OnParametersSetAsync()
    {
        View = ViewParameter?.ToLowerInvariant() switch
        {
            "map" => ExplorerView.ResourceMap,
            "inventory" => ExplorerView.Inventory,
            "changes" => ExplorerView.Changes,
            _ => ExplorerView.Overview
        };
        ScopeGroup = Blank(GroupParameter);
        ScopeResource = Blank(ResourceParameter);
        Selection = Blank(SelectParameter);
        Query = QueryParameter ?? "";
        if (searchDelay is null)
            searchText = Query;
        FlowOnly = FlowParameter == true;
        ShowReferences = ReferencesParameter == true;
        ShowDocumentation = DocumentationParameter != false;
        GroupBy = Blank(GroupByParameter);
        CompareName = Blank(CompareParameter);
        ReadState();
        await LoadBaselineAsync();
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!ReferenceEquals(State, TopologyService.Current))
                    await InvokeAsync(async () =>
                    {
                        ReadState();
                        await LoadBaselineAsync();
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
        version++;
        var overlay = ShowDocumentation ? State.Documentation : DocumentTopology.Empty;
        documentGroups = overlay.Groups.DistinctBy(group => group.Key, Ids).ToDictionary(group => group.Key, Ids);
        documentResources = overlay.Resources.DistinctBy(entry => entry.Resource.Id, Ids).ToDictionary(entry => entry.Resource.Id, Ids);
        var snapshotResources = State.Snapshot?.Resources ?? [];
        Resources = snapshotResources.Select(resource => documentResources.GetValueOrDefault(resource.Id)?.Resource ?? resource)
            .Concat(overlay.Resources.Select(entry => entry.Resource))
            .DistinctBy(resource => resource.Id, Ids).ToArray();
        AzureLinks = State.Snapshot?.Connections.Where(link => link.Source == EvidenceSource.Azure).ToArray() ?? [];
        byId = Resources.ToDictionary(resource => resource.Id, Ids);
        var definitions = State.Snapshot?.Groups ?? [];
        groupLocations = definitions.DistinctBy(group => group.Key, Ids).ToDictionary(group => group.Key, group => group.Location, Ids);
        groupTags = definitions.Where(group => group.Tags is not null).DistinctBy(group => group.Key, Ids)
            .ToDictionary(group => group.Key, group => group.Tags!, Ids);
        TagKeys = Resources.Where(resource => resource.Tags is not null).SelectMany(resource => resource.Tags!.Keys)
            .Concat(groupTags.Values.SelectMany(tags => tags.Keys)).Distinct(Ids).Order(Ids).ToArray();
        if (GroupBy is not null && !TagKeys.Contains(GroupBy, Ids))
            GroupBy = null;

        childCounts = Resources.Where(resource => resource.ParentId is not null).GroupBy(resource => resource.ParentId!, Ids)
            .ToDictionary(group => group.Key, group => group.Count(), Ids);
        groupOf = Resources.ToDictionary(resource => resource.Id, ComputeGroupKey, Ids);
        groupMembers = Resources.ToLookup(GroupKey, Ids);
        groupCounts = groupMembers.ToDictionary(group => group.Key, group => group.Count(), Ids);
        var navigable = Resources.Where(resource => !resource.External || documentResources.ContainsKey(resource.Id)).ToArray();
        populatedGroups = navigable.GroupBy(GroupKey, Ids).ToDictionary(group => group.Key, group => group.Count(), Ids);
        foreach (var resource in navigable)
            groupLocations.TryAdd(GroupKey(resource), resource.Location);
        var defined = GroupBy is null ? definitions.Select(group => group.Key).Where(populatedGroups.ContainsKey) : [];
        GroupKeys = defined.Concat(navigable.Select(GroupKey)).Concat(overlay.Groups.Select(group => group.Key))
            .Distinct(Ids).OrderBy(key => ArmScope.TryParseScope(key, out _, out _) ? 0 : 1)
            .ThenBy(SubscriptionLabel, Ids).ThenBy(GroupTitle, Ids).ToArray();

        if (View != ExplorerView.Overview)
            ScopeGroup = ScopeResource = null;
        if (ScopeResource is not null)
        {
            if (Find(ScopeResource) is { } focused)
                ScopeGroup = GroupKey(focused);
            else
                ResetScope();
        }
        else if (ScopeGroup is not null && !groupCounts.ContainsKey(ScopeGroup) && !GroupKeys.Contains(ScopeGroup, Ids))
            ResetScope();
        if (Selection is not null && SelectedNode is null)
            Selection = null;
    }

    private void ResetScope()
    {
        View = ExplorerView.Overview;
        ScopeGroup = ScopeResource = Selection = null;
    }

    private async Task LoadBaselineAsync()
    {
        if (!string.Equals(CompareName, baselineName, StringComparison.Ordinal))
        {
            baselineName = CompareName;
            baseline = CompareName is null ? null : await TopologyService.LoadHistoryAsync(CompareName, lifetime.Token);
        }
        diff = baseline is not null && State.Snapshot is { } current ? SnapshotDiff.Compare(baseline, current) : null;
        addedIds = diff?.Added.Select(resource => resource.Id).ToHashSet(Ids) ?? new HashSet<string>(Ids);
    }

    // The newest earlier capture whose topology differs from the current one.
    private string? DefaultBaseline() => State.Snapshot is { } snapshot && CurrentFingerprint() is { } current
        ? State.History.FirstOrDefault(entry => entry.CapturedAt <= snapshot.CapturedAt && entry.Fingerprint != current)?.Name
        : null;

    private string? CurrentFingerprint()
    {
        if (State.Snapshot is not { } snapshot)
            return null;
        if (currentFingerprint is not { } known || !ReferenceEquals(known.Snapshot, snapshot))
            currentFingerprint = known = (snapshot, SnapshotHistory.Fingerprint(snapshot));
        return known.Fingerprint;
    }

    private Task RefreshAzure() => Track(TopologyService.RefreshAzureAsync(lifetime.Token));

    private Task AnalyseDocuments() => Track(TopologyService.AnalyseDocumentsAsync(lifetime.Token));

    private async Task Track(Task work)
    {
        ReadState();
        await work;
        ReadState();
        await LoadBaselineAsync();
    }

    private void Navigate(IReadOnlyDictionary<string, object?> changes, bool replace = false) =>
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameters(changes), replace: replace);

    private void Go(string? view, string? group = null, string? resource = null, string? select = null,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        var changes = new Dictionary<string, object?>
        {
            ["view"] = view, ["group"] = group, ["resource"] = resource, ["select"] = select, ["q"] = null
        };
        foreach (var (key, value) in extra ?? NoChange)
            changes[key] = value;
        searchDelay?.Cancel();
        searchDelay = null;
        Navigate(changes);
    }

    private void ShowOverview() => Go(null);
    private void ShowResourceMap() => Go("map");
    private void ShowInventory() => Go("inventory");
    private void ShowChanges() => Go("changes", extra: new Dictionary<string, object?> { ["compare"] = CompareName ?? DefaultBaseline() });
    private void OpenGroup(string group) => Go(null, group: group, select: group);

    private void OpenResource(string id)
    {
        if (Find(id) is { } resource)
            Go(null, resource: resource.Id, select: resource.Id);
    }

    private void OpenNode(MapNode node)
    {
        if (node.Group is not null)
            OpenGroup(node.Group);
        else if (node.Resource is { } resource)
            OpenResource(resource.Id);
    }

    private void Select(string key) => Navigate(new Dictionary<string, object?> { ["select"] = key }, replace: true);
    private void SetDocumentation(bool visible) => Navigate(new Dictionary<string, object?> { ["docs"] = visible ? null : "false" });
    private void SetFlowOnly(ChangeEventArgs args) => Navigate(new Dictionary<string, object?> { ["flow"] = args.Value is true ? "true" : null });
    private void SetReferences(ChangeEventArgs args) => Navigate(new Dictionary<string, object?> { ["refs"] = args.Value is true ? "true" : null });
    private void SetCompare(ChangeEventArgs args) => Navigate(new Dictionary<string, object?> { ["compare"] = Blank(args.Value as string) });

    private void SetGroupBy(ChangeEventArgs args) => Navigate(new Dictionary<string, object?>
    {
        ["by"] = Blank(args.Value as string), ["group"] = null, ["resource"] = null, ["select"] = null
    });

    // Typing updates the box at once. The address, and with it the chart, follows after a short pause.
    private async Task OnSearchInput(ChangeEventArgs args)
    {
        searchText = args.Value as string ?? "";
        searchDelay?.Cancel();
        var delay = searchDelay = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, delay.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        searchDelay = null;
        Navigate(new Dictionary<string, object?> { ["q"] = searchText.Length == 0 ? null : searchText }, replace: true);
    }

    private MapLayout Layout
    {
        get
        {
            var key = (version, View, ScopeGroup, ScopeResource, Query, (FlowOnly, ShowReferences, ShowDocumentation, GroupBy, baselineName));
            if (layout is null || !Equals(layoutKey, key))
            {
                layout = ScopeResource is not null && Find(ScopeResource) is { } resource ? BuildResourceMap(resource)
                    : ScopeGroup is not null ? BuildGroupMap(ScopeGroup)
                    : View == ExplorerView.ResourceMap ? BuildFullMap() : BuildOverview();
                layoutKey = key;
            }
            return layout;
        }
    }

    private MapLayout BuildFullMap()
    {
        var nodes = Resources.Where(Matches).OrderBy(GroupKey, Ids).ThenBy(resource => resource.Id, Ids).Select(ResourceNode);
        return Project(nodes, id => id);
    }

    private MapLayout BuildOverview()
    {
        var keys = GroupKeys.Concat(Resources.Where(resource => resource.External).Select(GroupKey)).Distinct(Ids).ToList();
        if (!string.IsNullOrWhiteSpace(Query))
        {
            var matchingGroups = Resources.Where(Matches).Select(GroupKey).ToHashSet(Ids);
            keys = keys.Where(key => Contains(GroupTitle(key)) || matchingGroups.Contains(key)).ToList();
        }

        var groupLinks = FilteredLinks().Select(link => (From: Find(link.From), To: Find(link.To)))
            .Where(link => link.From is not null && link.To is not null)
            .Select(link => (From: GroupKey(link.From!), To: GroupKey(link.To!))).ToArray();
        var crossGroup = groupLinks.Where(link => !Same(link.From, link.To)).ToArray();
        var crossSources = crossGroup.Select(link => link.From).ToHashSet(Ids);
        var crossTargets = crossGroup.Select(link => link.To).ToHashSet(Ids);
        var linkGroups = groupLinks.SelectMany(link => new[] { link.From, link.To }).ToHashSet(Ids);
        return Project(keys.Select(GroupNode).OrderBy(node => crossSources.Contains(node.Key) ? 0 : crossTargets.Contains(node.Key) ? 1 : 2)
                .ThenByDescending(node => linkGroups.Contains(node.Key)).ThenBy(node => node.Name, Ids),
            endpoint => Find(endpoint) is { } resource ? GroupKey(resource) : null);
    }

    private MapLayout BuildGroupMap(string group)
    {
        var members = groupMembers[group].ToArray();
        var partition = members.ToDictionary(resource => resource.Id, resource => AncestorInGroup(resource, group).Id, Ids);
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
        var visible = nodes.DistinctBy(node => node.Key, Ids).ToArray();
        var keys = visible.Select(node => node.Key).ToHashSet(Ids);
        var links = FilteredLinks().Select(link => (From: endpoint(link.From), To: endpoint(link.To), Link: link))
            .Where(entry => entry.From is not null && entry.To is not null && keys.Contains(entry.From) && keys.Contains(entry.To))
            .GroupBy(entry => (entry.From!.ToUpperInvariant(), entry.To!.ToUpperInvariant(), entry.Link.Source, entry.Link.Kind))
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
        : Selection is not null && (groupCounts.ContainsKey(Selection) || GroupKeys.Contains(Selection, Ids)) ? GroupNode(Selection)
        : null;

    private Connection[] InspectedLinks
    {
        get
        {
            var key = (version, Selection, FlowOnly, ShowReferences, ShowDocumentation, GroupBy);
            if (inspected is null || !Equals(inspectedKey, key))
            {
                inspected = SelectedNode is not { } selected ? []
                    : FilteredLinks().Where(link => InSelection(link.From, selected) || InSelection(link.To, selected))
                        .OrderBy(link => link.Kind == ConnectionKind.DataFlow ? 0 : 1)
                        .ThenBy(link => link.Channel, Ids).ToArray();
                inspectedKey = key;
            }
            return inspected;
        }
    }

    private bool InSelection(string id, MapNode selected) => selected.Group is not null
        ? Find(id) is { } resource && Same(GroupKey(resource), selected.Group)
        : Same(id, selected.Key) || id.StartsWith(selected.Key + "/", StringComparison.OrdinalIgnoreCase);

    private MapNode GroupNode(string key)
    {
        var count = groupCounts.GetValueOrDefault(key);
        var total = $"{count} {(count == 1 ? "resource" : "resources")}";
        if (documentGroups.GetValueOrDefault(key) is { } documented)
        {
            var scope = Guid.TryParse(documented.Scope, out _) ? $"Subscription {documented.Scope}" : documented.Scope;
            return new MapNode(key, documented.Name, scope.Length == 0 ? "Documented systems" : scope,
                "groups", "External group", total, Group: key);
        }
        if (key.StartsWith(TagPrefix, StringComparison.Ordinal))
            return new MapNode(key, GroupTitle(key), $"Resources tagged {GroupBy}", "tag", "Tag group", total, Group: key);

        var subscriptionScope = IsSubscriptionScope(key);
        var location = groupLocations.GetValueOrDefault(key) ?? "";
        var subtitle = subscriptionScope ? "Subscription-level resources" : location.Length == 0 ? "Azure scope" : location;
        if (MultipleSubscriptions && !subscriptionScope && SubscriptionLabel(key) is { Length: > 0 } subscription)
            subtitle += " · " + subscription;
        return new MapNode(key, GroupTitle(key), subtitle, "groups",
            subscriptionScope ? "Subscription scope" : Same(key, ExternalSubscription) ? "Referenced scope" : "Resource group",
            total, Group: key);
    }

    private MapNode ResourceNode(TopologyResource resource)
    {
        var children = childCounts.GetValueOrDefault(resource.Id);
        var documented = documentResources.ContainsKey(resource.Id);
        return new MapNode(resource.Id, resource.Name, resource.Service, ResourceIcon.For(resource.Type),
            documented ? "Documented external" : resource.External ? "Referenced" :
                Find(resource.ParentId) is not null ? "Child resource" : GroupTitle(GroupKey(resource)),
            children == 0 ? "" : $"{children} {(children == 1 ? "child" : "children")}", resource,
            Added: addedIds.Contains(resource.Id));
    }

    private DocumentEvidence? NodeEvidence(MapNode node) => node.Group is { } group
        ? documentGroups.GetValueOrDefault(group)?.Evidence
        : documentResources.GetValueOrDefault(node.Key)?.Evidence;

    private string ResourceSource(TopologyResource resource) => documentResources.ContainsKey(resource.Id)
        ? "Documentation (external)" : resource.External ? "Azure reference" : "Azure inventory";

    // Generic ARM references are hidden unless asked for, because they rarely describe an architectural link.
    private IEnumerable<Connection> FilteredLinks()
    {
        IEnumerable<Connection> links = ShowDocumentation ? AzureLinks.Concat(State.Documentation.Links) : AzureLinks;
        if (!ShowReferences)
            links = links.Where(link => link.Kind != ConnectionKind.Reference);
        return FlowOnly ? links.Where(link => link.Kind == ConnectionKind.DataFlow) : links;
    }

    private bool Matches(TopologyResource resource) => Contains(resource.Name) || Contains(resource.Type) ||
        Contains(GroupTitle(resource.Group)) || (resource.External && Contains(GroupTitle(GroupKey(resource)))) ||
        resource.Tags?.Any(tag => Contains(tag.Value) || Contains($"{tag.Key}={tag.Value}")) == true;
    private bool Contains(string value) => value.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase);
    private TopologyResource? Find(string? id) => id is not null ? byId.GetValueOrDefault(id) : null;
    private static bool Same(string? left, string? right) => Ids.Equals(left, right);
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private string GroupKey(TopologyResource resource) => groupOf.GetValueOrDefault(resource.Id) ?? ComputeGroupKey(resource);

    private string ComputeGroupKey(TopologyResource resource)
    {
        if (documentResources.ContainsKey(resource.Id))
            return resource.Group;
        var subscription = resource.SubscriptionId;
        if (resource.External && State.Snapshot is { } snapshot && !snapshot.Covers(subscription))
            return ExternalSubscription;
        if (GroupBy is { } tag && !resource.External)
            return TagPrefix + (TagValue(resource, tag) ?? "");
        if (subscription.Length == 0)
            return resource.Group;
        return resource.Group.Length > 0 ? ArmScope.ResourceGroupKey(subscription, resource.Group) : ArmScope.SubscriptionKey(subscription);
    }

    // Child resources rarely carry tags, so the nearest tagged parent, then the resource group, supplies the value.
    private string? TagValue(TopologyResource resource, string key)
    {
        for (var cursor = resource; cursor is not null; cursor = Find(cursor.ParentId))
        {
            if (cursor.Tags is not null && cursor.Tags.TryGetValue(key, out var value))
                return value;
        }
        return resource.Group.Length > 0 && groupTags.GetValueOrDefault(ArmScope.ResourceGroupKey(resource.SubscriptionId, resource.Group))
            is { } tags && tags.TryGetValue(key, out var groupValue) ? groupValue : null;
    }

    private string GroupTitle(string key)
    {
        if (documentGroups.GetValueOrDefault(key) is { } documented)
            return documented.Name;
        if (key.StartsWith(TagPrefix, StringComparison.Ordinal))
            return key.Length > TagPrefix.Length ? $"{GroupBy}: {key[TagPrefix.Length..]}" : $"No {GroupBy} tag";
        if (ArmScope.TryParseScope(key, out var subscription, out var group))
            return group ?? (MultipleSubscriptions ? $"Subscription scope · {SubscriptionName(subscription)}" : "Subscription scope");
        return key.Length == 0 ? "Subscription scope" : key;
    }

    private bool IsSubscriptionScope(string key) => ArmScope.TryParseScope(key, out _, out var group) && group is null;

    private string SubscriptionLabel(string key) =>
        ArmScope.TryParseScope(key, out var subscription, out _) ? SubscriptionName(subscription) : "";

    private string SubscriptionName(string id) => State.Snapshot?.FindSubscription(id)?.Name ?? id;

    private static string KindLabel(Connection link) => link.Kind switch
    {
        ConnectionKind.DataFlow => link.Source == EvidenceSource.Documentation ? "Documented flow" : "Configured data path",
        ConnectionKind.Dependency => link.Source == EvidenceSource.Documentation ? "Documented dependency" : "Azure dependency",
        ConnectionKind.Access => "Managed identity access",
        _ => "ARM reference"
    };

    private static string RelationClass(Connection link) => link.Source == EvidenceSource.Documentation ? "documented" : link.Kind switch
    {
        ConnectionKind.DataFlow => "flow",
        ConnectionKind.Dependency => "dependency",
        ConnectionKind.Access => "access",
        _ => "azure"
    };

    // Opens the resource or scope in the Azure portal, in the directory that owns the captured subscription.
    private string? PortalLink(string id)
    {
        if (!id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase))
            return null;
        var tenant = State.Snapshot?.FindSubscription(ArmScope.SubscriptionOf(id))?.TenantId;
        var path = string.Join('/', id.Split('/').Select(Uri.EscapeDataString));
        return $"https://portal.azure.com/#{(tenant is null ? "" : "@" + Uri.EscapeDataString(tenant))}/resource{path}";
    }

    private string CaptureLabel(SnapshotHistoryEntry entry) =>
        entry.CapturedAt.ToLocalTime().ToString("dd MMM yyyy · HH:mm:ss") + (entry.Fingerprint == CurrentFingerprint() ? " (current topology)" : "");

    private string Name(string id) => Find(id)?.Name ?? baseline?.Resources.FirstOrDefault(resource => Same(resource.Id, id))?.Name ??
        (ArmId.TryParse(id, out var parsed) ? parsed.Name : id);

    private static string ChangeText(ResourceChange change) => string.Join("; ", change.Fields.Select(field => field switch
    {
        "Location" => $"Location {change.Before.Location} → {change.After.Location}",
        "SKU" => $"SKU {change.Before.Sku ?? "none"} → {change.After.Sku ?? "none"}",
        "Kind" => $"Kind {change.Before.Kind ?? "none"} → {change.After.Kind ?? "none"}",
        _ => $"Tags {change.Before.Tags?.ToString() ?? "none"} → {change.After.Tags?.ToString() ?? "none"}"
    }));

    private async Task ExportAsync(string format)
    {
        var stem = "azure-topology-" + Slug(Title);
        var (file, type, text) = format switch
        {
            "svg" => ($"{stem}.svg", "image/svg+xml", DiagramExport.Svg(Layout, Title)),
            "mermaid" => ($"{stem}.mmd", "text/plain", DiagramExport.Mermaid(Layout)),
            "drawio" => ($"{stem}.drawio", "application/xml", DiagramExport.DrawIo(Layout, Title)),
            _ => ($"{stem}.csv", "text/csv", DiagramExport.Csv(InventoryRows()))
        };
        await Js.InvokeVoidAsync("azureTopology.download", lifetime.Token, file, type, text);
    }

    private IEnumerable<string[]> InventoryRows() =>
        new[] { new[] { "Name", "Type", "Group", "Location", "Subscription", "Source", "Tags", "ID" } }
            .Concat(Resources.Where(Matches).OrderBy(resource => resource.Name, Ids).Select(resource => new[]
            {
                resource.Name, resource.Type, GroupTitle(GroupKey(resource)), resource.Location,
                resource.SubscriptionId.Length > 0 ? SubscriptionName(resource.SubscriptionId) : "",
                ResourceSource(resource), resource.Tags?.ToString() ?? "", resource.Id
            }));

    private static string Slug(string value)
    {
        var slug = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
            slug.Append(char.IsAsciiLetterOrDigit(character) ? character : '-');
        var text = string.Join('-', slug.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? "view" : text[..Math.Min(text.Length, 60)];
    }

    public void Dispose()
    {
        searchDelay?.Cancel();
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private enum ExplorerView { Overview, ResourceMap, Inventory, Changes }
}
