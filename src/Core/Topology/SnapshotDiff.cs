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

// Compares two Azure captures. Referenced resources outside the inventory are ignored because they
// appear and disappear with the links that mention them.
public sealed record SnapshotDiff(
    TopologyResource[] Added, TopologyResource[] Removed, ResourceChange[] Changed,
    Connection[] AddedLinks, Connection[] RemovedLinks)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public bool IsEmpty => Summary.IsEmpty;

    public ChangeSummary Summary => new(Added.Length, Removed.Length, Changed.Length, AddedLinks.Length, RemovedLinks.Length);

    public static SnapshotDiff Compare(AzureSnapshot baseline, AzureSnapshot current)
    {
        var before = baseline.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var after = current.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var changed = after.Values.Where(resource => before.ContainsKey(resource.Id))
            .Select(resource => new ResourceChange(before[resource.Id], resource, Fields(before[resource.Id], resource)))
            .Where(change => change.Fields.Length > 0);

        // Observed calls come and go with traffic, so only configured and documented links are compared.
        var beforeConfigured = baseline.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray();
        var afterConfigured = current.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray();
        var beforeLinks = beforeConfigured.ToLookup(LinkKey);
        var afterLinks = afterConfigured.ToLookup(LinkKey);
        return new SnapshotDiff(
            Sort(after.Values.Where(resource => !before.ContainsKey(resource.Id))),
            Sort(before.Values.Where(resource => !after.ContainsKey(resource.Id))),
            changed.OrderBy(change => change.After.Name, Ids).ThenBy(change => change.After.Id, Ids).ToArray(),
            afterConfigured.Where(link => !beforeLinks.Contains(LinkKey(link))).DistinctBy(LinkKey).ToArray(),
            beforeConfigured.Where(link => !afterLinks.Contains(LinkKey(link))).DistinctBy(LinkKey).ToArray());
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

    private static (string, string, ConnectionKind, string) LinkKey(Connection link) =>
        (link.From.ToUpperInvariant(), link.To.ToUpperInvariant(), link.Kind, link.Channel.ToUpperInvariant());
}
