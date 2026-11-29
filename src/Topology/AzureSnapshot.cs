using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

public sealed record AzureSnapshot(
    int Version, DateTimeOffset CapturedAt, string Subscription, string SubscriptionId,
    ResourceGroup[] Groups, TopologyResource[] Resources, Connection[] Connections, string[] Notices)
{
    public const int CurrentVersion = 1;
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

public sealed record ResourceGroup(string Name, string Location);

public sealed record TopologyResource(
    string Id, string Name, string Type, string Group, string Location,
    string? ParentId, string? Kind, string? Sku, bool External = false)
{
    [JsonIgnore] public string Service => Type.Split('/').Last();
}

public enum ConnectionKind { Dependency, DataFlow, Reference }
public enum EvidenceSource { Azure, Documentation }

public sealed record Connection(
    string From, string To, ConnectionKind Kind, string Channel,
    EvidenceSource Source, string Evidence, string? Document = null);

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
