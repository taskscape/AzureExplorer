namespace AzureArchitecture.Topology;

public sealed record SettingChange(string Name, string? Before, string? After);

public sealed record ResourceChange(TopologyResource Before, TopologyResource After, string[] Fields)
{
    // Each captured setting whose value was added, removed or changed.
    public SettingChange[] SettingChanges => (Before.Settings?.Keys ?? []).Concat(After.Settings?.Keys ?? [])
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
        .Select(name => new SettingChange(name, Before.Settings?.GetValueOrDefault(name), After.Settings?.GetValueOrDefault(name)))
        .Where(change => !string.Equals(change.Before, change.After, StringComparison.Ordinal)).ToArray();
}

public sealed record ChangeSummary(int Added, int Removed, int Changed, int AddedLinks, int RemovedLinks)
{
    public bool IsEmpty => Added + Removed + Changed + AddedLinks + RemovedLinks == 0;
}

// What a comparison left out because one of the captures couldn't read that part of Azure, and why. Each reason is
// a capture notice, prefixed with the capture it came from.
public sealed record UncomparedChanges(int Resources, int Links, string[] Reasons)
{
    public static UncomparedChanges None { get; } = new(0, 0, []);
    public bool IsEmpty => Reasons.Length == 0;
}

// Compares two Azure captures. Referenced resources outside the inventory are ignored because they
// appear and disappear with the links that mention them. What either capture couldn't read is left out rather than
// reported as added, removed or changed: a resource missing from a capture that failed to read it wasn't removed.
public sealed record SnapshotDiff(
    TopologyResource[] Added, TopologyResource[] Removed, ResourceChange[] Changed,
    Connection[] AddedLinks, Connection[] RemovedLinks, UncomparedChanges? Uncompared = null)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public bool IsEmpty => Summary.IsEmpty;

    public ChangeSummary Summary => new(Added.Length, Removed.Length, Changed.Length, AddedLinks.Length, RemovedLinks.Length);

    public static SnapshotDiff Compare(AzureSnapshot baseline, AzureSnapshot current)
    {
        var earlierGaps = new CaptureGaps(baseline);
        var laterGaps = new CaptureGaps(current);
        var reasons = new List<string>();
        var (skippedResources, skippedLinks) = (0, 0);
        bool Skip(CaptureGap? gap, bool earlier)
        {
            if (gap is null)
                return false;
            reasons.Add((earlier ? "Earlier capture: " : "This capture: ") + gap.Description);
            return true;
        }

        var before = baseline.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var after = current.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var added = after.Values.Where(resource => !before.ContainsKey(resource.Id)).ToList();
        var removed = before.Values.Where(resource => !after.ContainsKey(resource.Id)).ToList();
        skippedResources += added.RemoveAll(resource => Skip(earlierGaps.Covering(resource), earlier: true));
        skippedResources += removed.RemoveAll(resource => Skip(laterGaps.Covering(resource), earlier: false));

        var changed = new List<ResourceChange>();
        foreach (var resource in after.Values.Where(resource => before.ContainsKey(resource.Id)))
        {
            var fields = Fields(before[resource.Id], resource);
            // Settings come from a resource's details. Location, SKU, kind and tags come from the inventory and stay comparable.
            if (fields.Contains("Settings") &&
                (Skip(earlierGaps.Covering(before[resource.Id]), earlier: true) || Skip(laterGaps.Covering(resource), earlier: false)))
            {
                fields = fields.Where(field => field != "Settings").ToArray();
                skippedResources++;
            }
            if (fields.Length > 0)
                changed.Add(new ResourceChange(before[resource.Id], resource, fields));
        }

        // Observed calls come and go with traffic, so only configured and documented links are compared.
        var beforeConfigured = baseline.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray();
        var afterConfigured = current.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray();
        var beforeAll = baseline.Resources.DistinctBy(resource => resource.Id, Ids).ToDictionary(resource => resource.Id, Ids);
        var afterAll = current.Resources.DistinctBy(resource => resource.Id, Ids).ToDictionary(resource => resource.Id, Ids);
        // Without role names every access link reads "Role assignment", so access links are then matched by their ends.
        // Both captures' reasons are recorded, so the non-short-circuiting | is deliberate.
        var anonymous = afterConfigured.Concat(beforeConfigured).Where(link => link.Kind == ConnectionKind.Access)
            .Select(link => ArmScope.SubscriptionOf(link.From)).Distinct(Ids)
            .Where(subscription => Skip(earlierGaps.RoleNamesMissing(subscription), earlier: true) |
                Skip(laterGaps.RoleNamesMissing(subscription), earlier: false))
            .ToHashSet(Ids);
        (string, string, ConnectionKind, string) Key(Connection link) => LinkKey(link,
            link.Kind == ConnectionKind.Access && anonymous.Contains(ArmScope.SubscriptionOf(link.From)));

        var beforeLinks = beforeConfigured.ToLookup(Key);
        var afterLinks = afterConfigured.ToLookup(Key);
        var addedLinks = afterConfigured.Where(link => !beforeLinks.Contains(Key(link))).DistinctBy(Key).ToList();
        var removedLinks = beforeConfigured.Where(link => !afterLinks.Contains(Key(link))).DistinctBy(Key).ToList();
        skippedLinks += addedLinks.RemoveAll(link =>
            Skip(earlierGaps.Covering(link, beforeAll.GetValueOrDefault(link.From) ?? afterAll.GetValueOrDefault(link.From)), earlier: true));
        skippedLinks += removedLinks.RemoveAll(link =>
            Skip(laterGaps.Covering(link, afterAll.GetValueOrDefault(link.From) ?? beforeAll.GetValueOrDefault(link.From)), earlier: false));

        return new SnapshotDiff(Sort(added), Sort(removed),
            changed.OrderBy(change => change.After.Name, Ids).ThenBy(change => change.After.Id, Ids).ToArray(),
            addedLinks.ToArray(), removedLinks.ToArray(),
            new UncomparedChanges(skippedResources, skippedLinks, reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()));
    }

    private static TopologyResource[] Sort(IEnumerable<TopologyResource> resources) =>
        resources.OrderBy(resource => resource.Name, Ids).ThenBy(resource => resource.Id, Ids).ToArray();

    private static string[] Fields(TopologyResource before, TopologyResource after)
    {
        var fields = new List<string>();
        if (!Ids.Equals(before.Location, after.Location))
            fields.Add("Location");
        if (!string.Equals(before.Sku, after.Sku, StringComparison.Ordinal))
            fields.Add("SKU");
        if (!string.Equals(before.Kind, after.Kind, StringComparison.Ordinal))
            fields.Add("Kind");
        if (!Equals(before.Tags, after.Tags))
            fields.Add("Tags");
        if (!Equals(before.Settings, after.Settings))
            fields.Add("Settings");
        return fields.ToArray();
    }

    private static (string, string, ConnectionKind, string) LinkKey(Connection link, bool ignoreChannel = false) =>
        (link.From.ToUpperInvariant(), link.To.ToUpperInvariant(), link.Kind, ignoreChannel ? "" : link.Channel.ToUpperInvariant());
}
