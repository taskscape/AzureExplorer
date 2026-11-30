using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;

namespace AzureArchitecture.Visualiser.Components.Explorer;

internal sealed record DriftLink(Connection Documented, Connection? Azure);

// Compares the documented architecture with the captured Azure configuration. Relationships are compared between
// whole resources, so a documented link to a Service Bus namespace is confirmed by an Azure link to one of its
// topics, in either direction.
internal sealed class DriftReport
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private DriftReport(bool analysed, DriftLink[] confirmed, DriftLink[] unconfirmed, int outsideAzure, Connection[] undocumentedFlows,
        Connection[] undocumentedDependencies, TopologyResource[] unmentioned, int considered, DocumentReference[] missing)
    {
        Analysed = analysed;
        Confirmed = confirmed;
        Unconfirmed = unconfirmed;
        OutsideAzure = outsideAzure;
        UndocumentedFlows = undocumentedFlows;
        UndocumentedDependencies = undocumentedDependencies;
        Unmentioned = unmentioned;
        Considered = considered;
        Missing = missing;
    }

    public bool Analysed { get; }
    public DriftLink[] Confirmed { get; }
    // Documented links between Azure resources that the Azure configuration does not show.
    public DriftLink[] Unconfirmed { get; }
    // Documented links to systems outside the captured Azure inventory, which Azure cannot confirm.
    public int OutsideAzure { get; }
    // Azure data paths and identity access between resources that no document describes.
    public Connection[] UndocumentedFlows { get; }
    public Connection[] UndocumentedDependencies { get; }
    // Top-level resources whose name appears in no document.
    public TopologyResource[] Unmentioned { get; }
    public int Considered { get; }
    public DocumentReference[] Missing { get; }
    public int Coverage => Considered == 0 ? 100 : (int)Math.Round(100.0 * (Considered - Unmentioned.Length) / Considered);

    public static DriftReport Build(TopologyIndex index)
    {
        var documentation = index.State.Documentation;
        string Root(string id) => index.RootOf(id);
        static bool InAzure(string id) => id.StartsWith("/subscriptions/", StringComparison.OrdinalIgnoreCase);
        static (string, string) Pair(string left, string right) =>
            Ids.Compare(left, right) <= 0 ? (left.ToUpperInvariant(), right.ToUpperInvariant()) : (right.ToUpperInvariant(), left.ToUpperInvariant());

        // Observed calls are named first, because they show the application-level link a document describes.
        var azure = new Dictionary<(string, string), Connection>();
        foreach (var link in index.AzureLinks.OrderBy(link => link.Source == EvidenceSource.Telemetry ? 0 : 1))
        {
            var (from, to) = (Root(link.From), Root(link.To));
            if (!Ids.Equals(from, to))
                azure.TryAdd(Pair(from, to), link);
        }

        var confirmed = new List<DriftLink>();
        var unconfirmed = new List<DriftLink>();
        var documentedPairs = new HashSet<(string, string)>();
        var documentedRoots = new HashSet<string>(Ids);
        var outside = 0;
        foreach (var link in documentation.Links)
        {
            if (!InAzure(link.From) || !InAzure(link.To))
            {
                outside++;
                if (InAzure(link.From))
                    documentedRoots.Add(Root(link.From));
                if (InAzure(link.To))
                    documentedRoots.Add(Root(link.To));
                continue;
            }
            var (from, to) = (Root(link.From), Root(link.To));
            documentedRoots.Add(from);
            documentedRoots.Add(to);
            var key = Pair(from, to);
            documentedPairs.Add(key);
            if (azure.TryGetValue(key, out var match))
                confirmed.Add(new DriftLink(link, match));
            else
                unconfirmed.Add(new DriftLink(link, null));
        }

        var undocumented = index.AzureLinks.Where(link => link.Kind != ConnectionKind.Reference)
            .Select(link => (Link: link, From: Root(link.From), To: Root(link.To)))
            .Where(entry => !Ids.Equals(entry.From, entry.To) && !documentedPairs.Contains(Pair(entry.From, entry.To)))
            .DistinctBy(entry => (Pair(entry.From, entry.To), entry.Link.Kind, entry.Link.Channel.ToUpperInvariant()))
            .Select(entry => entry.Link)
            .OrderBy(link => index.Name(link.From), Ids).ThenBy(link => index.Name(link.To), Ids).ToArray();

        var candidates = (index.Snapshot?.Resources ?? []).Where(resource => !resource.External && resource.ParentId is null &&
                resource.Group.Length > 0 && !ResourceTypes.IsGovernance(resource.Type))
            .ToArray();
        var documentedIds = documentation.Resources.Select(entry => entry.Resource.Id).ToHashSet(Ids);
        var unmentioned = candidates.Where(resource => !index.State.Terms.Mentions(resource.Name) &&
                !documentedRoots.Contains(resource.Id) && !documentedIds.Contains(resource.Id))
            .OrderBy(resource => resource.Group, Ids).ThenBy(resource => resource.Name, Ids).ToArray();

        return new DriftReport(index.State.Analysed, confirmed.ToArray(), unconfirmed.ToArray(), outside,
            undocumented.Where(link => link.Kind is ConnectionKind.DataFlow or ConnectionKind.Access || link.Source == EvidenceSource.Telemetry).ToArray(),
            undocumented.Where(link => link.Kind == ConnectionKind.Dependency && link.Source != EvidenceSource.Telemetry).ToArray(),
            unmentioned, candidates.Length, documentation.MissingResources);
    }
}
