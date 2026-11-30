using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

// A short list of network, security and zone resilience settings read from a resource's ARM properties. Secrets,
// connection strings and application settings are never read, and addresses are not kept.
[JsonConverter(typeof(NameValueSetJsonConverter<SettingSet>))]
public sealed class SettingSet(IEnumerable<KeyValuePair<string, string>> settings) : NameValueSet(settings), INameValueSet<SettingSet>
{
    public const string PublicNetworkAccess = "publicNetworkAccess";
    public const string NetworkDefaultAction = "networkDefaultAction";
    public const string HttpsOnly = "httpsOnly";
    public const string MinimumTlsVersion = "minimumTlsVersion";
    public const string AllowBlobPublicAccess = "allowBlobPublicAccess";
    public const string LocalAuthentication = "localAuthentication";
    public const string ExternalIngress = "externalIngress";
    public const string InternalEnvironment = "internalEnvironment";
    public const string AdminUser = "adminUser";
    public const string PrivateEndpoints = "privateEndpoints";
    public const string Zones = "zones";
    public const string ZoneRedundant = "zoneRedundant";

    public static SettingSet Create(IEnumerable<KeyValuePair<string, string>> entries) => new(entries);

    // Reads the curated settings from a resource as returned by ARM or Resource Graph.
    public static SettingSet? Read(JsonElement resource)
    {
        var properties = Value(resource, "properties");
        if (properties.ValueKind != JsonValueKind.Object)
            return null;

        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !settings.ContainsKey(key))
                settings[key] = value.Trim();
        }

        Add(PublicNetworkAccess, Text(properties, "publicNetworkAccess"));
        Add(NetworkDefaultAction, Text(Value(properties, "networkAcls"), "defaultAction"));
        Add(NetworkDefaultAction, Text(Value(properties, "networkRuleSet"), "defaultAction"));
        Add(HttpsOnly, Flag(properties, "httpsOnly"));
        Add(HttpsOnly, Flag(properties, "supportsHttpsTrafficOnly"));
        foreach (var name in new[] { "minimumTlsVersion", "minimalTlsVersion", "minTlsVersion" })
            Add(MinimumTlsVersion, Text(properties, name));
        Add(MinimumTlsVersion, Text(Value(properties, "siteConfig"), "minTlsVersion"));
        Add(AllowBlobPublicAccess, Flag(properties, "allowBlobPublicAccess"));
        if (Flag(properties, "disableLocalAuth") is { } disabled)
            Add(LocalAuthentication, disabled == "true" ? "Disabled" : "Enabled");
        if (Flag(properties, "allowSharedKeyAccess") is { } sharedKey)
            Add(LocalAuthentication, sharedKey == "true" ? "Enabled" : "Disabled");
        Add(ExternalIngress, Flag(Value(Value(properties, "configuration"), "ingress"), "external"));
        Add(InternalEnvironment, Flag(Value(properties, "vnetConfiguration"), "internal"));
        Add(AdminUser, Flag(properties, "adminUserEnabled"));
        if (Value(properties, "privateEndpointConnections") is { ValueKind: JsonValueKind.Array } connections)
        {
            var approved = connections.EnumerateArray().Count(connection =>
                Text(Value(Value(connection, "properties"), "privateLinkServiceConnectionState"), "status") is not { } status ||
                status.Equals("Approved", StringComparison.OrdinalIgnoreCase));
            if (approved > 0)
                Add(PrivateEndpoints, approved.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Availability zones the resource is placed in, and the services' own zone redundancy switches.
        if (Value(resource, "zones") is { ValueKind: JsonValueKind.Array } zones)
            Add(Zones, string.Join(',', zones.EnumerateArray().Where(zone => zone.ValueKind == JsonValueKind.String)
                .Select(zone => zone.GetString()!.Trim()).Where(zone => zone.Length > 0).Distinct().Order(StringComparer.Ordinal)));
        Add(ZoneRedundant, Flag(properties, "zoneRedundant"));
        Add(ZoneRedundant, Flag(properties, "isZoneRedundant"));
        // Cosmos DB sets zone redundancy per region. The write region, with failover priority 0, decides.
        if (Value(properties, "locations") is { ValueKind: JsonValueKind.Array } locations)
            Add(ZoneRedundant, locations.EnumerateArray().Where(location => location.ValueKind == JsonValueKind.Object)
                .OrderBy(location => Value(location, "failoverPriority") is { ValueKind: JsonValueKind.Number } priority ? priority.GetInt32() : int.MaxValue)
                .Select(location => Flag(location, "isZoneRedundant")).FirstOrDefault());

        return settings.Count == 0 ? null : new SettingSet(settings);
    }

    private static JsonElement Value(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value : default;

    private static string? Text(JsonElement item, string property) =>
        Value(item, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? Flag(JsonElement item, string property) => Value(item, property).ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };
}

public enum Exposure { Unknown, Private, Restricted, Public }

public enum FindingSeverity { High, Medium, Low }

public sealed record SecurityFinding(string ResourceId, FindingSeverity Severity, string Title, string Detail);

// Classifies network exposure from captured settings and Azure relationships, and lists settings that weaken
// security. Exposure is reported only from explicit evidence: a missing setting leaves a resource Unknown.
public sealed class SecurityReview
{
    // Exposure findings. The exposure itself already describes them when captures are compared.
    public const string Reachable = "Reachable from the internet";
    public const string EntryPoint = "Internet entry point";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private const string NetworkInterface = "Microsoft.Network/networkInterfaces";
    private const string VirtualMachine = "Microsoft.Compute/virtualMachines";
    private const string ContainerApp = "Microsoft.App/containerApps";
    private const string ContainerEnvironment = "Microsoft.App/managedEnvironments";
    private static readonly HashSet<string> PrivilegedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Owner", "Contributor", "User Access Administrator", "Role Based Access Control Administrator"
    };
    private static readonly HashSet<string> EntryPoints = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Network/publicIPAddresses", "Microsoft.Cdn/profiles/afdEndpoints", "Microsoft.Cdn/profiles/endpoints",
        "Microsoft.Network/frontDoors"
    };

    private readonly Dictionary<string, (Exposure Level, string Reason)> exposure;

    private SecurityReview(Dictionary<string, (Exposure, string)> exposure, SecurityFinding[] findings)
    {
        this.exposure = exposure;
        Findings = findings;
    }

    public static SecurityReview Empty { get; } = new(new Dictionary<string, (Exposure, string)>(Ids), []);

    public SecurityFinding[] Findings { get; }

    public Exposure ExposureOf(string id) => exposure.TryGetValue(id, out var value) ? value.Level : Exposure.Unknown;

    public string? ExposureReason(string id) => exposure.TryGetValue(id, out var value) ? value.Reason : null;

    public int Count(Exposure level) => exposure.Values.Count(value => value.Level == level);

    public static SecurityReview Analyse(IReadOnlyCollection<TopologyResource> resources, IReadOnlyCollection<Connection> connections)
    {
        var byId = resources.Where(resource => !resource.External).DistinctBy(resource => resource.Id, Ids)
            .ToDictionary(resource => resource.Id, Ids);
        var result = new Dictionary<string, (Exposure Level, string Reason)>(Ids);
        var findings = new List<SecurityFinding>();
        var azureConfiguration = connections.Where(link => link.Source == EvidenceSource.Azure &&
            link.Kind is ConnectionKind.Reference or ConnectionKind.Dependency).ToArray();
        var hosting = azureConfiguration.Where(link => Ids.Equals(link.Evidence, "properties.environmentId") ||
            Ids.Equals(link.Evidence, "properties.managedEnvironmentId")).ToLookup(link => link.From, link => link.To, Ids);

        foreach (var resource in byId.Values)
        {
            var classification = Ids.Equals(resource.Type, ContainerApp)
                ? ClassifyContainerApp(resource, hosting[resource.Id], byId) : Classify(resource);
            if (classification is { } classified)
                result[resource.Id] = classified;
        }

        // A public IP makes the resources that attach it reachable, and a network interface passes that on to its VM.
        var publicAddresses = byId.Values.Where(resource => Ids.Equals(resource.Type, "Microsoft.Network/publicIPAddresses"))
            .Select(resource => resource.Id).ToHashSet(Ids);
        var holders = azureConfiguration.Where(link => publicAddresses.Contains(link.To))
            .Select(link => PublicIpHolder(link, byId)).OfType<string>().ToHashSet(Ids);
        var interfaces = holders.Where(id => Ids.Equals(byId[id].Type, NetworkInterface)).ToHashSet(Ids);
        foreach (var link in azureConfiguration)
        {
            if (interfaces.Contains(link.To) && Ids.Equals(link.Evidence, "properties.networkProfile.networkInterfaces[].id") &&
                Ids.Equals(byId.GetValueOrDefault(link.From)?.Type, VirtualMachine))
                holders.Add(link.From);
            if (interfaces.Contains(link.From) && Ids.Equals(link.Evidence, "properties.virtualMachine.id") &&
                Ids.Equals(byId.GetValueOrDefault(link.To)?.Type, VirtualMachine))
                holders.Add(link.To);
        }
        foreach (var holder in holders)
            result[holder] = (Exposure.Public, "Attached to a public IP address");

        foreach (var (id, (level, reason)) in result)
        {
            if (level != Exposure.Public)
                continue;
            var entryPoint = EntryPoints.Contains(byId[id].Type);
            findings.Add(new SecurityFinding(id, entryPoint ? FindingSeverity.Low : FindingSeverity.Medium,
                entryPoint ? EntryPoint : Reachable, reason));
        }

        foreach (var resource in byId.Values)
        {
            if (resource.Settings is not { } settings)
                continue;
            if (settings.GetValueOrDefault(SettingSet.HttpsOnly) == "false")
                findings.Add(new(resource.Id, FindingSeverity.High, "Accepts plain HTTP", "HTTPS-only is turned off."));
            if (settings.GetValueOrDefault(SettingSet.MinimumTlsVersion) is { } tls && WeakTls(tls))
                findings.Add(new(resource.Id, FindingSeverity.High, "Allows TLS below 1.2", $"Minimum TLS version is {tls}."));
            if (settings.GetValueOrDefault(SettingSet.AllowBlobPublicAccess) == "true")
                findings.Add(new(resource.Id, FindingSeverity.High, "Allows anonymous blob access",
                    "Containers in this account can be made publicly readable."));
            if (settings.GetValueOrDefault(SettingSet.AdminUser) == "true")
                findings.Add(new(resource.Id, FindingSeverity.Medium, "Admin user enabled", "The registry admin account is enabled."));
            if (settings.GetValueOrDefault(SettingSet.LocalAuthentication) == "Enabled")
                findings.Add(new(resource.Id, FindingSeverity.Low, "Key-based access enabled",
                    "Shared keys or local authentication are accepted alongside Microsoft Entra ID."));
        }

        foreach (var link in connections.Where(link => link.Kind == ConnectionKind.Access && PrivilegedRoles.Contains(link.Channel) &&
                     byId.ContainsKey(link.From)))
        {
            var target = byId.TryGetValue(link.To, out var resource) ? resource.Name : ArmId.TryParse(link.To, out var parsed) ? parsed.Name : link.To;
            findings.Add(new(link.From, FindingSeverity.High, "Privileged role assignment",
                $"Its managed identity holds {link.Channel} on {target}."));
        }

        return new SecurityReview(result, findings
            .OrderBy(finding => finding.Severity).ThenBy(finding => byId[finding.ResourceId].Name, Ids)
            .ThenBy(finding => finding.Title, StringComparer.Ordinal).ToArray());
    }

    private static string? PublicIpHolder(Connection link, Dictionary<string, TopologyResource> resources)
    {
        if (!resources.TryGetValue(link.From, out var owner))
            return null;
        var path = link.Evidence.ToLowerInvariant();
        if (path == "properties.publicipaddress.id" && owner.ParentId is { } parentId &&
            resources.TryGetValue(parentId, out var parent))
        {
            // ARM can return the IP configuration as a child with its own ID and properties.
            if (Ids.Equals(owner.Type, parent.Type + "/ipConfigurations"))
                path = "properties.ipconfigurations[].properties.publicipaddress.id";
            else if (Ids.Equals(owner.Type, parent.Type + "/frontendIPConfigurations"))
                path = "properties.frontendipconfigurations[].properties.publicipaddress.id";
            owner = parent;
        }

        return (owner.Type.ToLowerInvariant(), path) switch
        {
            ("microsoft.network/networkinterfaces" or "microsoft.network/virtualnetworkgateways" or
                "microsoft.network/azurefirewalls" or "microsoft.network/bastionhosts", "properties.ipconfigurations[].properties.publicipaddress.id") => owner.Id,
            ("microsoft.network/loadbalancers" or "microsoft.network/applicationgateways", "properties.frontendipconfigurations[].properties.publicipaddress.id") => owner.Id,
            ("microsoft.network/azurefirewalls", "properties.managementipconfiguration.properties.publicipaddress.id") => owner.Id,
            _ => null
        };
    }

    private static (Exposure, string)? ClassifyContainerApp(TopologyResource app, IEnumerable<string> environmentIds,
        Dictionary<string, TopologyResource> resources)
    {
        var ingress = app.Settings?.GetValueOrDefault(SettingSet.ExternalIngress);
        if (ingress == "false")
            return (Exposure.Private, "Ingress is internal only");
        if (ingress != "true")
            return null;

        var hosts = environmentIds.Distinct(Ids).Take(2).ToArray();
        if (hosts.Length != 1 || !resources.TryGetValue(hosts[0], out var environment) || !Ids.Equals(environment.Type, ContainerEnvironment))
            return null;
        return Classify(environment) switch
        {
            { Item1: Exposure.Private } => (Exposure.Private, "The Container Apps environment has private inbound access"),
            { Item1: Exposure.Restricted } => (Exposure.Restricted, "The Container Apps environment restricts inbound access"),
            { Item1: Exposure.Public } => (Exposure.Public, "External ingress is enabled in a public Container Apps environment"),
            _ => null
        };
    }

    private static (Exposure, string)? Classify(TopologyResource resource)
    {
        if (EntryPoints.Contains(resource.Type))
            return (Exposure.Public, "Public endpoint by design");
        var settings = resource.Settings;
        if (Ids.Equals(resource.Type, ContainerEnvironment) && settings?.GetValueOrDefault(SettingSet.InternalEnvironment) == "true")
            return (Exposure.Private, "The Container Apps environment has an internal load balancer");
        switch (settings?.GetValueOrDefault(SettingSet.PublicNetworkAccess)?.ToLowerInvariant())
        {
            case "disabled":
                return (Exposure.Private, "Public network access is disabled");
            case "securedbyperimeter":
                return (Exposure.Restricted, "Public network access is secured by a network perimeter");
            case "enabled":
                return settings.GetValueOrDefault(SettingSet.NetworkDefaultAction)?.Equals("Deny", StringComparison.OrdinalIgnoreCase) == true
                    ? (Exposure.Restricted, "Public network access is limited by firewall rules")
                    : (Exposure.Public, "Public network access is enabled for all networks");
        }
        if (settings?.GetValueOrDefault(SettingSet.NetworkDefaultAction)?.Equals("Deny", StringComparison.OrdinalIgnoreCase) == true)
            return (Exposure.Restricted, "Network access is limited by firewall rules");
        return null;
    }

    private static bool WeakTls(string value)
    {
        var version = value.ToUpperInvariant().Replace("TLS", "").Replace('_', '.').Trim('.', ' ');
        return version is "1.0" or "1.1" or "1" or "10" or "11";
    }
}
