namespace AzureArchitecture.Topology;

// A resource whose exposure crossed the public boundary. Before is null for a resource added since the baseline,
// and After is null for one removed since.
public sealed record ExposureChange(TopologyResource Resource, Exposure? Before, Exposure? After);

// How security moved between two captures: resources that became or stopped being reachable from the internet,
// findings that appeared or were resolved, and Defender for Cloud and Advisor security recommendations when both
// captures include them. Resources that either capture couldn't fully read, and their direct neighbours, whose
// exposure can depend on them, are left out and counted in NotCompared. So is a recommendation source either
// capture couldn't read.
public sealed record SecurityChanges(
    ExposureChange[] Exposed, ExposureChange[] Closed, SecurityFinding[] NewFindings, SecurityFinding[] ResolvedFindings,
    AzureRecommendation[] NewRecommendations, AzureRecommendation[] ResolvedRecommendations, int NotCompared = 0)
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

        var uncertain = Uncertain(baseline, current);
        var skipped = new HashSet<string>(Ids);
        bool Comparable(string id)
        {
            if (!uncertain.Contains(id))
                return true;
            skipped.Add(id);
            return false;
        }

        var exposed = later.Values
            .Where(resource => after.ExposureOf(resource.Id) == Exposure.Public && before.ExposureOf(resource.Id) != Exposure.Public)
            .Where(resource => Comparable(resource.Id))
            .OrderBy(resource => resource.Name, Ids)
            .Select(resource => new ExposureChange(resource, earlier.ContainsKey(resource.Id) ? before.ExposureOf(resource.Id) : null, Exposure.Public))
            .ToArray();
        var closed = earlier.Values
            .Where(resource => before.ExposureOf(resource.Id) == Exposure.Public && after.ExposureOf(resource.Id) != Exposure.Public)
            .Where(resource => Comparable(resource.Id))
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
            var (earlierGaps, laterGaps) = (new CaptureGaps(baseline), new CaptureGaps(current));
            IEnumerable<AzureRecommendation> Security(IEnumerable<AzureRecommendation> items) =>
                items.Where(item => item.Category.Equals("Security", StringComparison.OrdinalIgnoreCase) &&
                    earlierGaps.RecommendationsMissing(item.Source) is null && laterGaps.RecommendationsMissing(item.Source) is null);
            static (string, RecommendationSource, string) Key(AzureRecommendation item) => (item.ResourceId.ToUpperInvariant(), item.Source, item.Title);
            var previousKeys = Security(previous).Select(Key).ToHashSet();
            var nextKeys = Security(next).Select(Key).ToHashSet();
            added = Security(next).Where(item => !previousKeys.Contains(Key(item))).ToArray();
            resolved = Security(previous).Where(item => !nextKeys.Contains(Key(item))).ToArray();
        }

        var newFindings = Settings(after).Where(finding => !beforeFindings.Contains(FindingKey(finding)) && Comparable(finding.ResourceId)).ToArray();
        var resolvedFindings = Settings(before).Where(finding => !afterFindings.Contains(FindingKey(finding)) && Comparable(finding.ResourceId)).ToArray();
        return new SecurityChanges(exposed, closed, newFindings, resolvedFindings, added, resolved, skipped.Count);
    }

    // Resources whose security either capture can't vouch for: those a gap covers, the ends of links a gap covers,
    // and their direct neighbours, because exposure follows links such as subnets, security groups and Private Link.
    private static HashSet<string> Uncertain(AzureSnapshot baseline, AzureSnapshot current)
    {
        var uncertain = new HashSet<string>(Ids);
        var (earlier, later) = (new CaptureGaps(baseline), new CaptureGaps(current));
        if (earlier.IsEmpty && later.IsEmpty)
            return uncertain;
        var resources = baseline.Resources.Concat(current.Resources).DistinctBy(resource => resource.Id, Ids).ToDictionary(resource => resource.Id, Ids);
        foreach (var resource in resources.Values)
        {
            if (earlier.Covering(resource) is not null || later.Covering(resource) is not null)
                uncertain.Add(resource.Id);
        }
        var links = baseline.Connections.Concat(current.Connections).Where(link => link.Source == EvidenceSource.Azure).ToArray();
        foreach (var link in links)
        {
            var holder = resources.GetValueOrDefault(link.From);
            if (earlier.Covering(link, holder) is not null || later.Covering(link, holder) is not null)
            {
                uncertain.Add(link.From);
                uncertain.Add(link.To);
            }
        }
        foreach (var link in links.Where(link => uncertain.Contains(link.From) || uncertain.Contains(link.To)).ToArray())
        {
            uncertain.Add(link.From);
            uncertain.Add(link.To);
        }
        return uncertain;
    }
}
