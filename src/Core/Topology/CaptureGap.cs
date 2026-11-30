namespace AzureArchitecture.Topology;

// Part of a capture that couldn't be read. Resources at Scope or below it, of Type when one is given, may be missing
// or incomplete, and so may the links they hold. A comparison leaves them out instead of reporting them as removed,
// added or changed. Description is the capture notice that reported it. Transient gaps came from throttling, a
// timeout or an outage, and a later capture is likely to read them.
public sealed record CaptureGap(string Scope, string? Type, string Description, bool Transient)
{
    // Access links are labelled with role names. Without them every link reads "Role assignment".
    public const string RoleDefinitions = "Microsoft.Authorization/roleDefinitions";
    public const string RoleAssignments = "Microsoft.Authorization/roleAssignments";
    public const string DefenderRecommendations = "Microsoft.Security/assessments";
    public const string AdvisorRecommendations = "Microsoft.Advisor/recommendations";

    // One resource's details: its settings, the children described in its properties and the links it holds.
    public static CaptureGap Details(string resourceId, string description, bool transient) => new(resourceId, null, description, transient);

    // Every resource of a type below a scope, such as role assignments in a subscription or blob services of an account.
    public static CaptureGap Collection(string scope, string type, string description, bool transient) => new(scope, type, description, transient);

    // Recommendations from one source. They aren't resources, so the scope is the whole capture.
    public static CaptureGap Recommendations(RecommendationSource source, string description, bool transient) =>
        new("", source == RecommendationSource.Defender ? DefenderRecommendations : AdvisorRecommendations, description, transient);

    public bool IsValid() => Scope is not null && Description is not null && (Type is null || Type.Length > 0);

    // Whether this gap can explain a difference in the resource with this ID and type.
    public bool Covers(string id, string type) =>
        (Scope.Length == 0 || id.Equals(Scope, StringComparison.OrdinalIgnoreCase) ||
         id.StartsWith(Scope + "/", StringComparison.OrdinalIgnoreCase)) &&
        (Type is null || type.Equals(Type, StringComparison.OrdinalIgnoreCase) || type.StartsWith(Type + "/", StringComparison.OrdinalIgnoreCase));
}

// The gaps of one capture, for checking which resources and links it can't vouch for.
public sealed class CaptureGaps
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly CaptureGap[] gaps;

    public CaptureGaps(AzureSnapshot snapshot) => gaps = snapshot.Gaps ?? [];

    public bool IsEmpty => gaps.Length == 0;

    public CaptureGap? Covering(TopologyResource resource) => gaps.FirstOrDefault(gap => gap.Type is not
        (CaptureGap.RoleDefinitions or CaptureGap.DefenderRecommendations or CaptureGap.AdvisorRecommendations) && gap.Covers(resource.Id, resource.Type));

    // A link is uncertain when the resource holding it is, or when it came from a collection that couldn't be read,
    // such as an access link from a role assignment. The holder is looked up in the capture the link came from.
    public CaptureGap? Covering(Connection link, TopologyResource? holder)
    {
        if (link.Source != EvidenceSource.Azure)
            return null;
        if (holder is not null && Covering(holder) is { } gap)
            return gap;
        return gaps.FirstOrDefault(gap => gap.Type is { } type && link.Evidence.StartsWith(type + "/", StringComparison.OrdinalIgnoreCase) &&
            (InScope(gap, link.From) || InScope(gap, link.To)));
    }

    // Role names are missing for access links in this subscription, so only their endpoints can be compared.
    public CaptureGap? RoleNamesMissing(string subscriptionId) => gaps.FirstOrDefault(gap => gap.Type == CaptureGap.RoleDefinitions &&
        InScope(gap, ArmScope.SubscriptionKey(subscriptionId) + "/"));

    public CaptureGap? RecommendationsMissing(RecommendationSource source) => gaps.FirstOrDefault(gap =>
        gap.Type == (source == RecommendationSource.Defender ? CaptureGap.DefenderRecommendations : CaptureGap.AdvisorRecommendations));

    private static bool InScope(CaptureGap gap, string id) =>
        gap.Scope.Length == 0 || id.StartsWith(gap.Scope + "/", StringComparison.OrdinalIgnoreCase) || Ids.Equals(id, gap.Scope);
}
