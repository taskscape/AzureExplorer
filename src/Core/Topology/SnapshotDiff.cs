namespace AzureArchitecture.Topology;

public sealed record ResourceChange(TopologyResource Before, TopologyResource After, string[] Fields);

// Compares two Azure captures. Referenced resources outside the inventory are ignored because they
// appear and disappear with the links that mention them.
public sealed record SnapshotDiff(
    TopologyResource[] Added, TopologyResource[] Removed, ResourceChange[] Changed,
    Connection[] AddedLinks, Connection[] RemovedLinks)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public bool IsEmpty => Added.Length + Removed.Length + Changed.Length + AddedLinks.Length + RemovedLinks.Length == 0;

    public static SnapshotDiff Compare(AzureSnapshot baseline, AzureSnapshot current)
    {
        var before = baseline.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var after = current.Resources.Where(resource => !resource.External).ToDictionary(resource => resource.Id, Ids);
        var changed = after.Values.Where(resource => before.ContainsKey(resource.Id))
            .Select(resource => new ResourceChange(before[resource.Id], resource, Fields(before[resource.Id], resource)))
            .Where(change => change.Fields.Length > 0);

        var beforeLinks = baseline.Connections.ToLookup(LinkKey);
        var afterLinks = current.Connections.ToLookup(LinkKey);
        return new SnapshotDiff(
            Sort(after.Values.Where(resource => !before.ContainsKey(resource.Id))),
            Sort(before.Values.Where(resource => !after.ContainsKey(resource.Id))),
            changed.OrderBy(change => change.After.Name, Ids).ThenBy(change => change.After.Id, Ids).ToArray(),
            current.Connections.Where(link => !beforeLinks.Contains(LinkKey(link))).DistinctBy(LinkKey).ToArray(),
            baseline.Connections.Where(link => !afterLinks.Contains(LinkKey(link))).DistinctBy(LinkKey).ToArray());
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
        return fields.ToArray();
    }

    private static (string, string, ConnectionKind, string) LinkKey(Connection link) =>
        (link.From.ToUpperInvariant(), link.To.ToUpperInvariant(), link.Kind, link.Channel.ToUpperInvariant());
}
