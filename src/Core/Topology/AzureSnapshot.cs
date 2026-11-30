using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

public sealed record AzureSnapshot(
    int Version, DateTimeOffset CapturedAt, SubscriptionInfo[] Subscriptions,
    ResourceGroup[] Groups, TopologyResource[] Resources, Connection[] Connections, string[] Notices,
    CostSummary? Costs = null)
{
    public const int CurrentVersion = 3;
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
                ids.Contains(link.From) && ids.Contains(link.To) && link.Channel is not null && link.Evidence is not null) &&
            Notices.All(notice => notice is not null) &&
            (Costs is null || Costs.Resources is not null && Costs.From <= Costs.To &&
                Costs.Resources.All(cost => cost is not null && !string.IsNullOrWhiteSpace(cost.ResourceId) && cost.Currency is not null));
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
public enum EvidenceSource { Azure, Documentation }

public sealed record Connection(
    string From, string To, ConnectionKind Kind, string Channel,
    EvidenceSource Source, string Evidence, string? Document = null);

// Actual cost per resource over a period, as reported by Cost Management. Collected only when requested.
public sealed record CostSummary(DateOnly From, DateOnly To, ResourceCost[] Resources);

public sealed record ResourceCost(string ResourceId, decimal Amount, string Currency);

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

    private static bool IsProvider(string[] parts, int index) => index <= parts.Length - 4 &&
        parts[index].Equals("providers", StringComparison.OrdinalIgnoreCase) && parts[index + 1].Contains('.');
}
