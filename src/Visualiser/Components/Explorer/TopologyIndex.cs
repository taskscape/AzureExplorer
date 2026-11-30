using System.Globalization;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Pages;
using AzureArchitecture.Visualiser.Services;

namespace AzureArchitecture.Visualiser.Components.Explorer;

// The lookups behind every view, built once for each captured state, documentation choice, tag grouping and
// comparison. Views and components read from it instead of scanning the inventory on every render.
internal sealed class TopologyIndex
{
    public const string ExternalSubscription = "External subscription";
    private const string TagPrefix = "tag:";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private readonly Dictionary<string, TopologyResource> byId;
    private readonly Dictionary<string, string> groupOf;
    private readonly Dictionary<string, int> childCounts;
    private readonly Dictionary<string, int> groupCounts;
    private readonly Dictionary<string, string> groupLocations;
    private readonly Dictionary<string, TagSet> groupTags;
    private readonly Dictionary<string, TopologyResource> ghosts;
    private readonly HashSet<string> addedIds;
    private readonly HashSet<string> changedIds;
    private readonly HashSet<string> exposedAncestors;
    private readonly Dictionary<string, Dictionary<string, decimal>> ownCosts = new(Ids);
    private readonly Dictionary<string, Dictionary<string, decimal>> groupCosts = new(Ids);
    private readonly Dictionary<string, Dictionary<string, decimal>> totalCosts = new(Ids);
    private DriftReport? drift;
    private readonly Dictionary<string, int> dependents = new(Ids);
    private TraceGraph? dependencyGraph;
    private TopologyResource[]? atRisk;
    private UnusedResource[]? unused;
    private ILookup<string, UnusedResource>? unusedById;
    private ILookup<string, AzureRecommendation>? recommendations;
    private ILookup<string, ResourceChangeRecord>? changeRecords;
    private SecurityChanges? securityChanges;

    public TopologyIndex(MapState state, bool showDocumentation, string? groupBy, AzureSnapshot? baseline)
    {
        State = state;
        ShowDocumentation = showDocumentation;
        Baseline = baseline;
        Diff = baseline is not null && state.Snapshot is { } current ? SnapshotDiff.Compare(baseline, current) : null;
        addedIds = Diff?.Added.Select(resource => resource.Id).ToHashSet(Ids) ?? new HashSet<string>(Ids);
        changedIds = Diff?.Changed.Select(change => change.After.Id).ToHashSet(Ids) ?? new HashSet<string>(Ids);
        ghosts = Diff?.Removed.ToDictionary(resource => resource.Id, Ids) ?? new Dictionary<string, TopologyResource>(Ids);
        RemovedLinks = Diff?.RemovedLinks.Where(link => link.Source == EvidenceSource.Azure).ToHashSet() ?? [];

        var overlay = showDocumentation ? state.Documentation : DocumentTopology.Empty;
        DocumentGroups = overlay.Groups.DistinctBy(group => group.Key, Ids).ToDictionary(group => group.Key, Ids);
        DocumentResources = overlay.Resources.Where(entry => !ghosts.ContainsKey(entry.Resource.Id))
            .DistinctBy(entry => entry.Resource.Id, Ids).ToDictionary(entry => entry.Resource.Id, Ids);
        var snapshotResources = state.Snapshot?.Resources ?? [];
        Resources = snapshotResources.Select(resource => DocumentResources.GetValueOrDefault(resource.Id)?.Resource ?? resource)
            .Concat(DocumentResources.Values.Select(entry => entry.Resource))
            .Where(resource => !ghosts.ContainsKey(resource.Id))
            .DistinctBy(resource => resource.Id, Ids).ToArray();
        // Azure configuration and the calls Application Insights observed: everything Azure itself shows.
        AzureLinks = state.Snapshot?.Connections.Where(link => link.Source != EvidenceSource.Documentation).ToArray() ?? [];
        DocumentLinks = showDocumentation ? state.Documentation.Links : [];
        byId = Resources.ToDictionary(resource => resource.Id, Ids);

        var definitions = state.Snapshot?.Groups ?? [];
        groupLocations = definitions.DistinctBy(group => group.Key, Ids).ToDictionary(group => group.Key, group => group.Location, Ids);
        groupTags = definitions.Where(group => group.Tags is not null).DistinctBy(group => group.Key, Ids)
            .ToDictionary(group => group.Key, group => group.Tags!, Ids);
        TagKeys = Resources.Where(resource => resource.Tags is not null).SelectMany(resource => resource.Tags!.Keys)
            .Concat(groupTags.Values.SelectMany(tags => tags.Keys)).Distinct(Ids).Order(Ids).ToArray();
        GroupBy = groupBy is not null && TagKeys.Contains(groupBy, Ids) ? TagKeys.First(key => Ids.Equals(key, groupBy)) : null;

        childCounts = Resources.Where(resource => resource.ParentId is not null).GroupBy(resource => resource.ParentId!, Ids)
            .ToDictionary(group => group.Key, group => group.Count(), Ids);
        groupOf = Resources.ToDictionary(resource => resource.Id, ComputeGroupKey, Ids);
        GroupMembers = Resources.ToLookup(GroupKey, Ids);
        groupCounts = GroupMembers.ToDictionary(group => group.Key, group => group.Count(), Ids);
        var navigable = Resources.Where(resource => !resource.External || DocumentResources.ContainsKey(resource.Id)).ToArray();
        PopulatedGroups = navigable.GroupBy(GroupKey, Ids).ToDictionary(group => group.Key, group => group.Count(), Ids);
        foreach (var resource in navigable)
            groupLocations.TryAdd(GroupKey(resource), resource.Location);
        var defined = GroupBy is null ? definitions.Select(group => group.Key).Where(PopulatedGroups.ContainsKey) : [];
        GroupKeys = defined.Concat(navigable.Select(GroupKey)).Concat(overlay.Groups.Select(group => group.Key))
            .Distinct(Ids).OrderBy(key => ArmScope.TryParseScope(key, out _, out _) ? 0 : 1)
            .ThenBy(SubscriptionLabel, Ids).ThenBy(GroupTitle, Ids).ToArray();

        Security = state.Snapshot is { } snapshot ? SecurityReview.Analyse(snapshot.Resources, snapshot.Connections) : SecurityReview.Empty;
        exposedAncestors = new HashSet<string>(Ids);
        foreach (var resource in Resources.Where(resource => Security.ExposureOf(resource.Id) == Exposure.Public))
        {
            for (var parent = Find(resource.ParentId); parent is not null; parent = Find(parent.ParentId))
                exposedAncestors.Add(parent.Id);
        }
        IndexCosts(state.Snapshot?.Costs);
    }

    public MapState State { get; }
    public AzureSnapshot? Snapshot => State.Snapshot;
    public bool ShowDocumentation { get; }
    public string? GroupBy { get; }
    public AzureSnapshot? Baseline { get; }
    public SnapshotDiff? Diff { get; }
    public TopologyResource[] Resources { get; }
    public Connection[] AzureLinks { get; }
    public Connection[] DocumentLinks { get; }
    public string[] GroupKeys { get; }
    public string[] TagKeys { get; }
    public ILookup<string, TopologyResource> GroupMembers { get; }
    public IReadOnlyDictionary<string, int> PopulatedGroups { get; }
    public IReadOnlyDictionary<string, DocumentGroup> DocumentGroups { get; }
    public IReadOnlyDictionary<string, DocumentResource> DocumentResources { get; }
    public IReadOnlyCollection<TopologyResource> Ghosts => ghosts.Values;
    public HashSet<Connection> RemovedLinks { get; }
    public SecurityReview Security { get; }
    public CostSummary? Costs => State.Snapshot?.Costs;
    public bool MultipleSubscriptions => State.Snapshot?.Subscriptions.Length > 1;
    public bool HasTopology => State.Snapshot is not null || GroupKeys.Length > 0;
    public int GroupCount => GroupKeys.Count(key => !IsSubscriptionScope(key));
    public int RelationshipCount => AzureLinks.Length + DocumentLinks.Length;
    public DriftReport Drift => drift ??= DriftReport.Build(this);

    public TopologyResource? Find(string? id) => id is not null ? byId.GetValueOrDefault(id) : null;

    // Finds a current resource or one removed since the compared capture.
    public TopologyResource? FindAny(string? id) => id is null ? null : byId.GetValueOrDefault(id) ?? ghosts.GetValueOrDefault(id);

    public bool IsRemoved(string id) => ghosts.ContainsKey(id);
    public int ChildCount(string id) => childCounts.GetValueOrDefault(id);
    public int GroupSize(string key) => groupCounts.GetValueOrDefault(key);
    public bool IsGroup(string? key) => key is not null && (groupCounts.ContainsKey(key) || GroupKeys.Contains(key, Ids));

    public string GroupKey(TopologyResource resource) => groupOf.GetValueOrDefault(resource.Id) ?? ComputeGroupKey(resource);

    // The topmost ancestor present in the inventory, used to compare relationships between whole resources.
    public string RootOf(string id)
    {
        var cursor = FindAny(id);
        if (cursor is null)
            return id;
        while (FindAny(cursor.ParentId) is { } parent)
            cursor = parent;
        return cursor.Id;
    }

    public bool IsRoot(string id) => Ids.Equals(RootOf(id), id);

    public bool IsGovernance(TopologyResource resource) => ResourceTypes.IsGovernance(resource.Type);

    public int GovernanceCount => Resources.Count(IsGovernance);

    // How many resources are affected if this one fails or changes: everything that depends on it, sends it data or
    // receives its data, directly or through others, by the rules in TraceGraph. It is counted between whole resources on the relationships the folded
    // resource map shows by default, without generic ARM references and governance, so a child resource reports
    // the count of its topmost parent.
    // Each count is traced when first asked for, so the sidebar's few lookups stay cheap on a large estate.
    public int Dependents(string id)
    {
        var root = RootOf(id);
        if (dependents.TryGetValue(root, out var known))
            return known;
        return dependents[root] = (dependencyGraph ??= DependencyGraph()).Distances(root, TraceMode.Impact).Count - 1;
    }

    private TraceGraph DependencyGraph()
    {
        bool Governed(string id) => FindAny(id) is { } resource && IsGovernance(resource);
        return new TraceGraph(AzureLinks.Concat(DocumentLinks).Where(link => link.Kind != ConnectionKind.Reference)
            .Select(link => (From: RootOf(link.From), To: RootOf(link.To), Link: TraceGraph.Classify(link, FindAny)))
            .Where(edge => !Ids.Equals(edge.From, edge.To) && !Governed(edge.From) && !Governed(edge.To))
            .DistinctBy(edge => (edge.From.ToUpperInvariant(), edge.To.ToUpperInvariant(), edge.Link)));
    }

    public (ZoneResilience Level, string Reason) ResilienceOf(TopologyResource resource) => ResilienceReview.Classify(resource);

    // Resources in one zone, or without zone redundancy, that other resources depend on. The most depended on come first.
    public TopologyResource[] AtRisk => atRisk ??= (Snapshot?.Resources ?? [])
        .Where(resource => !resource.External && ResilienceOf(resource).Level is ZoneResilience.NotZoneRedundant or ZoneResilience.SingleZone &&
            Dependents(resource.Id) > 0)
        .OrderByDescending(resource => Dependents(resource.Id)).ThenBy(resource => resource.Name, Ids).ToArray();

    public UnusedResource[] Unused => unused ??= Snapshot is { } snapshot ? UsageReview.Analyse(snapshot.Resources, snapshot.Connections) : [];

    public IEnumerable<UnusedResource> UnusedFor(string id) => (unusedById ??= Unused.ToLookup(entry => entry.ResourceId, Ids))[id];

    public ResourceGroup[] EmptyGroups => Snapshot is { } snapshot ? UsageReview.EmptyGroups(snapshot) : [];

    // Defender for Cloud and Advisor recommendations, or none when the capture didn't include them.
    public AzureRecommendation[] Recommendations => Snapshot?.Recommendations ?? [];

    public IEnumerable<AzureRecommendation> RecommendationsFor(string id) =>
        (recommendations ??= Recommendations.ToLookup(item => item.ResourceId, Ids))[id];

    // Security findings and recommendations that appeared or were resolved since the compared capture.
    public SecurityChanges? SecurityChanges => securityChanges ??= Baseline is { } baseline && Snapshot is { } current
        ? Topology.SecurityChanges.Compare(baseline, current, Security) : null;

    // Changes Azure recorded for a resource between the compared capture and the current one, newest first.
    public ResourceChangeRecord[] ChangesSinceBaseline(string id) => Baseline is { } baseline && Snapshot is { ChangeLog: { } log } current
        ? (changeRecords ??= log.Records.ToLookup(record => record.ResourceId, Ids))[id]
            .Where(record => record.ChangedAt > baseline.CapturedAt && record.ChangedAt <= current.CapturedAt).ToArray()
        : [];

    public NodeMark MarkOf(string id) => ghosts.ContainsKey(id) ? NodeMark.Removed : addedIds.Contains(id) ? NodeMark.Added
        : changedIds.Contains(id) ? NodeMark.Changed : NodeMark.None;

    public Exposure ExposureOf(TopologyResource resource) => Security.ExposureOf(resource.Id);

    // Whether a child resource folded into this card is reachable from the internet.
    public bool HasExposedChild(string id) => exposedAncestors.Contains(id);

    private string ComputeGroupKey(TopologyResource resource)
    {
        if (DocumentResources.ContainsKey(resource.Id))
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
        for (var cursor = resource; cursor is not null; cursor = FindAny(cursor.ParentId))
        {
            if (cursor.Tags is not null && cursor.Tags.TryGetValue(key, out var value))
                return value;
        }
        return resource.Group.Length > 0 && groupTags.GetValueOrDefault(ArmScope.ResourceGroupKey(resource.SubscriptionId, resource.Group))
            is { } tags && tags.TryGetValue(key, out var groupValue) ? groupValue : null;
    }

    public string GroupTitle(string key)
    {
        if (DocumentGroups.GetValueOrDefault(key) is { } documented)
            return documented.Name;
        if (key.StartsWith(TagPrefix, StringComparison.Ordinal))
            return key.Length > TagPrefix.Length ? $"{GroupBy}: {key[TagPrefix.Length..]}" : $"No {GroupBy} tag";
        if (ArmScope.TryParseScope(key, out var subscription, out var group))
            return group ?? (MultipleSubscriptions ? $"Subscription scope · {SubscriptionName(subscription)}" : "Subscription scope");
        return key.Length == 0 ? "Subscription scope" : key;
    }

    public bool IsSubscriptionScope(string key) => ArmScope.TryParseScope(key, out _, out var group) && group is null;

    public string SubscriptionLabel(string key) =>
        ArmScope.TryParseScope(key, out var subscription, out _) ? SubscriptionName(subscription) : "";

    public string SubscriptionName(string id) => State.Snapshot?.FindSubscription(id)?.Name ?? id;

    public string Name(string id) => FindAny(id)?.Name ?? Baseline?.Resources.FirstOrDefault(resource => Ids.Equals(resource.Id, id))?.Name ??
        (ArmId.TryParse(id, out var parsed) ? parsed.Name : GroupTitle(id));

    public MapNode GroupNode(string key)
    {
        var count = groupCounts.GetValueOrDefault(key);
        var total = $"{count} {(count == 1 ? "resource" : "resources")}" + CostSuffix(groupCosts.GetValueOrDefault(key));
        if (DocumentGroups.GetValueOrDefault(key) is { } documented)
        {
            var scope = Guid.TryParse(documented.Scope, out _) ? $"Subscription {documented.Scope}" : documented.Scope;
            return new MapNode(key, documented.Name, scope.Length == 0 ? "Documented systems" : scope,
                "groups", "External group", total, Group: key);
        }
        var exposed = GroupMembers[key].Any(resource => ExposureOf(resource) == Exposure.Public);
        if (key.StartsWith(TagPrefix, StringComparison.Ordinal))
            return new MapNode(key, GroupTitle(key), $"Resources tagged {GroupBy}", "tag", "Tag group", total, Group: key, Exposed: exposed);

        var subscriptionScope = IsSubscriptionScope(key);
        var location = groupLocations.GetValueOrDefault(key) ?? "";
        var subtitle = subscriptionScope ? "Subscription-level resources" : location.Length == 0 ? "Azure scope" : location;
        if (MultipleSubscriptions && !subscriptionScope && SubscriptionLabel(key) is { Length: > 0 } subscription)
            subtitle += " · " + subscription;
        return new MapNode(key, GroupTitle(key), subtitle, "groups",
            subscriptionScope ? "Subscription scope" : Ids.Equals(key, ExternalSubscription) ? "Referenced scope" : "Resource group",
            total, Group: key, Exposed: exposed);
    }

    public MapNode ResourceNode(TopologyResource resource)
    {
        var children = childCounts.GetValueOrDefault(resource.Id);
        var documented = DocumentResources.ContainsKey(resource.Id);
        var mark = MarkOf(resource.Id);
        var meta = (children == 0 ? "" : $"{children} {(children == 1 ? "child" : "children")}") + CostSuffix(totalCosts.GetValueOrDefault(resource.Id));
        return new MapNode(resource.Id, resource.Name, resource.Service, ResourceIcon.For(resource.Type),
            documented ? "Documented external" : resource.External ? "Referenced" :
                FindAny(resource.ParentId) is not null ? "Child resource" : GroupTitle(GroupKey(resource)),
            meta.TrimStart(' ', '·'), resource, Mark: mark, Exposed: mark != NodeMark.Removed && ExposureOf(resource) == Exposure.Public);
    }

    public DocumentEvidence? NodeEvidence(MapNode node) => node.Group is { } group
        ? DocumentGroups.GetValueOrDefault(group)?.Evidence
        : DocumentResources.GetValueOrDefault(node.Key)?.Evidence;

    public string ResourceSource(TopologyResource resource) => DocumentResources.ContainsKey(resource.Id)
        ? "Documentation (external)" : resource.External ? "Azure reference" : "Azure inventory";

    // Opens the resource or scope in the Azure portal, in the directory that owns the captured subscription.
    public string? PortalLink(string id)
    {
        if (!id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase) || IsRemoved(id))
            return null;
        var tenant = State.Snapshot?.FindSubscription(ArmScope.SubscriptionOf(id))?.TenantId;
        var path = string.Join('/', id.Split('/').Select(Uri.EscapeDataString));
        return $"https://portal.azure.com/#{(tenant is null ? "" : "@" + Uri.EscapeDataString(tenant))}/resource{path}";
    }

    public string CaptureLabel(SnapshotHistoryEntry entry, string? currentFingerprint) =>
        entry.CapturedAt.ToLocalTime().ToString("dd MMM yyyy · HH:mm:ss") + (entry.Fingerprint == currentFingerprint ? " (current topology)" : "");

    // Cost of the resource itself, and of the resource with its child resources.
    public string? OwnCost(string id) => FormatCost(ownCosts.GetValueOrDefault(id));
    public IReadOnlyDictionary<string, decimal>? OwnCostTotals(string id) => ownCosts.GetValueOrDefault(id);
    public decimal? OwnCostAmount(string id) => OwnCostTotals(id)?.Values.Sum();
    public string? TotalCost(string id) => FormatCost(totalCosts.GetValueOrDefault(id));
    public decimal CostAmount(string id) => totalCosts.GetValueOrDefault(id)?.Values.Sum() ?? 0;
    public string? GroupCost(string key) => FormatCost(groupCosts.GetValueOrDefault(key));
    public string? TotalCostLabel => Costs is { } costs ? FormatCost(costs.Resources.GroupBy(cost => cost.Currency)
        .ToDictionary(group => group.Key, group => group.Sum(cost => cost.Amount))) : null;

    private void IndexCosts(CostSummary? costs)
    {
        if (costs is null)
            return;
        static void Add(Dictionary<string, Dictionary<string, decimal>> totals, string key, ResourceCost cost)
        {
            var byCurrency = totals.TryGetValue(key, out var existing) ? existing : totals[key] = new(StringComparer.Ordinal);
            byCurrency[cost.Currency] = byCurrency.GetValueOrDefault(cost.Currency) + cost.Amount;
        }

        foreach (var cost in costs.Resources)
        {
            Add(ownCosts, cost.ResourceId, cost);
            // A resource's total includes its children. Costs of deleted resources still count towards their group.
            for (var cursor = Find(cost.ResourceId); cursor is not null; cursor = Find(cursor.ParentId))
                Add(totalCosts, cursor.Id, cost);
            var group = Find(cost.ResourceId) is { } owner ? GroupKey(owner)
                : ArmId.TryParse(cost.ResourceId, out var parsed) && GroupBy is null
                    ? GroupKeys.FirstOrDefault(key => Ids.Equals(key, parsed.Group.Length > 0
                        ? ArmScope.ResourceGroupKey(parsed.SubscriptionId, parsed.Group) : ArmScope.SubscriptionKey(parsed.SubscriptionId)))
                    : null;
            if (group is not null)
                Add(groupCosts, group, cost);
        }
    }

    private static string CostSuffix(Dictionary<string, decimal>? costs) => FormatCost(costs) is { } text ? " · " + text : "";

    public static string? FormatCost(IReadOnlyDictionary<string, decimal>? costs) => costs is null || costs.Count == 0 ? null
        : string.Join(" + ", costs.OrderBy(cost => cost.Key, StringComparer.Ordinal).Select(cost =>
            cost.Value.ToString(cost.Value >= 100 ? "N0" : "N2", CultureInfo.CurrentCulture) + (cost.Key.Length > 0 ? " " + cost.Key : "")));
}
