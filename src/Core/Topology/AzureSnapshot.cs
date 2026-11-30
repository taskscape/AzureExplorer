using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

public sealed record AzureSnapshot(
    int Version, DateTimeOffset CapturedAt, SubscriptionInfo[] Subscriptions,
    ResourceGroup[] Groups, TopologyResource[] Resources, Connection[] Connections, string[] Notices,
    CostSummary? Costs = null, AzureRecommendation[]? Recommendations = null, ChangeLog? ChangeLog = null,
    TelemetryWindow? Telemetry = null, CaptureGap[]? Gaps = null)
{
    public const int CurrentVersion = 6;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // A display name for the capture: the subscription name, or the first name and a count for several.
    [JsonIgnore]
    public string Title => Subscriptions.Length switch
    {
        0 => "Azure",
        1 => Subscriptions[0].Name,
        var count => $"{Subscriptions[0].Name} + {count - 1} more"
    };

    [JsonIgnore] public string[] SubscriptionIds => Subscriptions.Select(subscription => subscription.Id).ToArray();

    public bool Covers(string subscriptionId) =>
        Subscriptions.Any(subscription => subscription.Id.Equals(subscriptionId, StringComparison.OrdinalIgnoreCase));

    public SubscriptionInfo? FindSubscription(string subscriptionId) =>
        Subscriptions.FirstOrDefault(subscription => subscription.Id.Equals(subscriptionId, StringComparison.OrdinalIgnoreCase));

    public bool IsValid()
    {
        if (Version != CurrentVersion || Subscriptions is not { Length: > 0 } || Groups is null || Resources is null ||
            Connections is null || Notices is null || CapturedAt == default ||
            Subscriptions.Any(subscription => subscription is null || !Guid.TryParse(subscription.Id, out _) ||
                string.IsNullOrWhiteSpace(subscription.Name)))
            return false;

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Resources.All(r => r is not null && !string.IsNullOrEmpty(r.Name) && !string.IsNullOrEmpty(r.Type) &&
                r.Group is not null && r.Location is not null && !string.IsNullOrWhiteSpace(r.Id) && ids.Add(r.Id) &&
                (r.ParentId is null || r.Id.StartsWith(r.ParentId + "/", StringComparison.OrdinalIgnoreCase))) &&
            Groups.All(group => group is not null && !string.IsNullOrWhiteSpace(group.Name) && group.Location is not null &&
                Guid.TryParse(group.SubscriptionId, out _)) &&
            Connections.All(link => link is not null && link.From is not null && link.To is not null &&
                ids.Contains(link.From) && ids.Contains(link.To) && link.Channel is not null && link.Evidence is not null &&
                (link.Calls is null || link.Calls.Calls >= 0 && link.Calls.Failed >= 0 && link.Calls.Failed <= link.Calls.Calls)) &&
            (Telemetry is null || Telemetry.From <= Telemetry.To && Telemetry.UnmatchedCalls >= 0) &&
            (Gaps is null || Gaps.All(gap => gap is not null && gap.IsValid())) &&
            Notices.All(notice => notice is not null) &&
            (Costs is null || Costs.Resources is not null && Costs.From <= Costs.To &&
                Costs.Resources.All(cost => cost is not null && !string.IsNullOrWhiteSpace(cost.ResourceId) && cost.Currency is not null)) &&
            (Recommendations is null || Recommendations.All(recommendation => recommendation is not null &&
                !string.IsNullOrWhiteSpace(recommendation.ResourceId) && !string.IsNullOrWhiteSpace(recommendation.Title) &&
                recommendation.Category is not null)) &&
            (ChangeLog is null || ChangeLog.Records is not null && ChangeLog.Records.All(record => record is not null &&
                !string.IsNullOrWhiteSpace(record.ResourceId) && record.ChangeType is not null && record.Properties is not null));
    }
}

public sealed record SubscriptionInfo(string Id, string Name, string? TenantId = null);

public sealed record ResourceGroup(string Name, string Location, string SubscriptionId, TagSet? Tags = null)
{
    [JsonIgnore] public string Key => ArmScope.ResourceGroupKey(SubscriptionId, Name);
}

public sealed record TopologyResource(
    string Id, string Name, string Type, string Group, string Location,
    string? ParentId, string? Kind, string? Sku, bool External = false, TagSet? Tags = null, SettingSet? Settings = null)
{
    [JsonIgnore] public string Service => Type.Split('/').Last();
    [JsonIgnore] public string SubscriptionId => ArmScope.SubscriptionOf(Id);
}

public enum ConnectionKind { Dependency, DataFlow, Reference, Access }
// Azure configuration, architecture documents, or calls that Application Insights observed between resources.
public enum EvidenceSource { Azure, Documentation, Telemetry }

public sealed record Connection(
    string From, string To, ConnectionKind Kind, string Channel,
    EvidenceSource Source, string Evidence, string? Document = null, CallStats? Calls = null);

// How often a caller called a dependency during the telemetry window, and how many of those calls failed.
public sealed record CallStats(long Calls, long Failed);

// The period Application Insights calls were read for. Calls whose caller or target isn't a captured resource are
// only counted, never named, because their targets can be any host or address.
public sealed record TelemetryWindow(DateTimeOffset From, DateTimeOffset To, long UnmatchedCalls);

// Actual cost per resource over a period, as reported by Cost Management. Collected only when requested.
public sealed record CostSummary(DateOnly From, DateOnly To, ResourceCost[] Resources);

public sealed record ResourceCost(string ResourceId, decimal Amount, string Currency);

public enum RecommendationSource { Defender, Advisor }

// An unhealthy Microsoft Defender for Cloud assessment or an Azure Advisor recommendation, read from Resource Graph.
// Advisor categories are Cost, Security, HighAvailability, OperationalExcellence and Performance. Defender
// assessments use Security. Savings are Advisor's estimate, yearly when Advisor reports a yearly amount.
public sealed record AzureRecommendation(
    string ResourceId, RecommendationSource Source, string Category, FindingSeverity Severity, string Title,
    string? Action = null, decimal? Savings = null, string? Currency = null, bool SavingsPerYear = false);

// Who changed which resource, from Resource Graph change history, which keeps 14 days. Only the names of the
// changed properties are kept, never their values. Collected only when requested, because ChangedBy can be a
// person's sign-in name.
public sealed record ChangeLog(DateTimeOffset From, ResourceChangeRecord[] Records);

public sealed record ResourceChangeRecord(
    string ResourceId, DateTimeOffset ChangedAt, string ChangeType, string? ChangedBy, string? ChangedByType,
    string? ClientType, string? Operation, string[] Properties)
{
    // Background changes that Azure made without a user or application request.
    [JsonIgnore] public bool BySystem => string.Equals(ChangedByType, "System", StringComparison.OrdinalIgnoreCase);
}

// Resource groups and subscriptions are addressed by their ARM IDs, so equally named groups stay apart.
public static class ArmScope
{
    private const string Prefix = "/subscriptions/";

    public static string SubscriptionKey(string subscriptionId) => Prefix + subscriptionId;

    public static string ResourceGroupKey(string subscriptionId, string group) => $"{Prefix}{subscriptionId}/resourceGroups/{group}";

    public static string SubscriptionOf(string id)
    {
        if (!id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return "";
        var end = id.IndexOf('/', Prefix.Length);
        return end < 0 ? id[Prefix.Length..] : id[Prefix.Length..end];
    }

    public static bool TryParseScope(string key, out string subscriptionId, out string? group)
    {
        subscriptionId = "";
        group = null;
        var parts = key.Split('/');
        if (parts is not ["", var subscriptions, var subscription, ..] ||
            !subscriptions.Equals("subscriptions", StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(subscription, out _))
            return false;
        if (parts.Length == 3)
        {
            subscriptionId = subscription;
            return true;
        }
        if (parts.Length != 5 || !parts[3].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase) || parts[4].Length == 0)
            return false;
        (subscriptionId, group) = (subscription, parts[4]);
        return true;
    }
}

public static class ArmId
{
    public static bool TryParse(string value, out TopologyResource resource)
    {
        resource = null!;
        if (value.StartsWith("subscriptions/", StringComparison.OrdinalIgnoreCase))
            value = "/" + value;

        var parts = value.TrimEnd('/').Split('/');
        if (parts.Length < 6 || parts[0].Length != 0 ||
            !parts[1].Equals("subscriptions", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(parts[2], out _))
            return false;

        var groupScoped = parts[3].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase);
        var provider = groupScoped ? 5 : 3;
        // Subscription diagnostic settings can return this legacy namespace from the Monitor API.
        if (!groupScoped && parts.Length == 7 &&
            parts[4].Equals("TopologyResourceManager", StringComparison.OrdinalIgnoreCase) &&
            parts[5].Equals("diagnosticSettings", StringComparison.OrdinalIgnoreCase))
            parts[4] = "Microsoft.Insights";

        if (!IsProvider(parts, provider) || (parts.Length - provider - 2) % 2 != 0)
            return false;

        for (var index = provider + 4; index <= parts.Length - 4; index += 2)
        {
            if (IsProvider(parts, index))
                provider = index;
        }

        for (var index = provider + 1; index < parts.Length; index++)
        {
            if (parts[index].Length == 0 || parts[index] is "." or ".." ||
                parts[index].Any(c => char.IsControl(c) || c is '?' or '#' or '\\' or '"'))
                return false;
        }

        var group = groupScoped ? parts[4] : "";
        var type = string.Join('/', parts.Skip(provider + 1).Where((_, index) => index == 0 || index % 2 == 1));
        string? parent = null;
        if (parts.Length > provider + 4)
            parent = string.Join('/', parts[..^2]);
        else if (provider > 5)
            parent = string.Join('/', parts[..provider]);

        resource = new TopologyResource(string.Join('/', parts), parts[^1], type, group, "", parent, null, null);
        return true;
    }

    // Names a resource with the resources it belongs to, such as stcontoso/default for a blob service or
    // order-sql/diagnostics for an extension resource on a SQL server. Returns the ID itself when it isn't a resource ID.
    public static string QualifiedName(string id)
    {
        if (!TryParse(id, out var resource))
            return id;
        var names = new List<string> { resource.Name };
        while (resource.ParentId is { } parent && TryParse(parent, out resource))
            names.Add(resource.Name);
        names.Reverse();
        return string.Join('/', names);
    }

    private static bool IsProvider(string[] parts, int index) => index <= parts.Length - 4 &&
        parts[index].Equals("providers", StringComparison.OrdinalIgnoreCase) && parts[index + 1].Contains('.');
}
