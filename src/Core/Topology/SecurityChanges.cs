namespace AzureArchitecture.Topology;

// A resource whose exposure crossed the public boundary. Before is null for a resource added since the baseline,
// and After is null for one removed since.
public sealed record ExposureChange(TopologyResource Resource, Exposure? Before, Exposure? After);

// How security moved between two captures: resources that became or stopped being reachable from the internet,
// findings that appeared or were resolved, and Defender for Cloud and Advisor security recommendations when both
// captures include them.
public sealed record SecurityChanges(
    ExposureChange[] Exposed, ExposureChange[] Closed, SecurityFinding[] NewFindings, SecurityFinding[] ResolvedFindings,
    AzureRecommendation[] NewRecommendations, AzureRecommendation[] ResolvedRecommendations)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public bool IsEmpty => Exposed.Length + Closed.Length + NewFindings.Length + ResolvedFindings.Length + NewRecommendations.Length +
        ResolvedRecommendations.Length == 0;

    public static SecurityChanges Compare(AzureSnapshot baseline, AzureSnapshot current, SecurityReview? currentReview = null)
    {
        var before = SecurityReview.Analyse(baseline.Resources, baseline.Connections);
        var after = currentReview ?? SecurityReview.Analyse(current.Resources, current.Connections);
        var earlier = baseline.Resources.Where(resource => !resource.External).DistinctBy(resource => resource.Id, Ids)
            .ToDictionary(resource => resource.Id, Ids);
        var later = current.Resources.Where(resource => !resource.External).DistinctBy(resource => resource.Id, Ids)
            .ToDictionary(resource => resource.Id, Ids);

        var exposed = later.Values
            .Where(resource => after.ExposureOf(resource.Id) == Exposure.Public && before.ExposureOf(resource.Id) != Exposure.Public)
            .OrderBy(resource => resource.Name, Ids)
            .Select(resource => new ExposureChange(resource, earlier.ContainsKey(resource.Id) ? before.ExposureOf(resource.Id) : null, Exposure.Public))
            .ToArray();
        var closed = earlier.Values
            .Where(resource => before.ExposureOf(resource.Id) == Exposure.Public && after.ExposureOf(resource.Id) != Exposure.Public)
            .OrderBy(resource => resource.Name, Ids)
            .Select(resource => new ExposureChange(later.GetValueOrDefault(resource.Id) ?? resource, Exposure.Public,
                later.ContainsKey(resource.Id) ? after.ExposureOf(resource.Id) : null))
            .ToArray();

        // Exposure findings are covered by the exposure changes above.
        static IEnumerable<SecurityFinding> Settings(SecurityReview review) =>
            review.Findings.Where(finding => finding.Title is not (SecurityReview.Reachable or SecurityReview.EntryPoint));
        static (string, string) FindingKey(SecurityFinding finding) => (finding.ResourceId.ToUpperInvariant(), finding.Title);
        var beforeFindings = Settings(before).Select(FindingKey).ToHashSet();
        var afterFindings = Settings(after).Select(FindingKey).ToHashSet();

        AzureRecommendation[] added = [], resolved = [];
        if (baseline.Recommendations is { } previous && current.Recommendations is { } next)
        {
            static IEnumerable<AzureRecommendation> Security(IEnumerable<AzureRecommendation> items) =>
                items.Where(item => item.Category.Equals("Security", StringComparison.OrdinalIgnoreCase));
            static (string, RecommendationSource, string) Key(AzureRecommendation item) => (item.ResourceId.ToUpperInvariant(), item.Source, item.Title);
            var previousKeys = Security(previous).Select(Key).ToHashSet();
            var nextKeys = Security(next).Select(Key).ToHashSet();
            added = Security(next).Where(item => !previousKeys.Contains(Key(item))).ToArray();
            resolved = Security(previous).Where(item => !nextKeys.Contains(Key(item))).ToArray();
        }

        return new SecurityChanges(exposed, closed,
            Settings(after).Where(finding => !beforeFindings.Contains(FindingKey(finding))).ToArray(),
            Settings(before).Where(finding => !afterFindings.Contains(FindingKey(finding))).ToArray(),
            added, resolved);
    }
}
