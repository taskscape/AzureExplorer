namespace AzureArchitecture.Topology;

public enum ZoneResilience { Unknown, NotZoneRedundant, SingleZone, ZoneRedundant, NotApplicable }

// Classifies how a resource survives the loss of one availability zone. Like exposure, it is reported only from
// explicit evidence: the zones the resource is placed in, the service's zone redundancy setting, or a storage
// SKU. A resource without any of them is not determined, unless zones don't apply to it at all.
public static class ResilienceReview
{
    // Virtual networks and their filters span every zone of a region, identities and DNS are regional or global
    // metadata, and Front Door, CDN and Traffic Manager are global. A zone outage takes none of them down.
    private static readonly string[] ZoneIndependent =
    [
        "Microsoft.Network/virtualNetworks", "Microsoft.Network/networkSecurityGroups", "Microsoft.Network/applicationSecurityGroups",
        "Microsoft.Network/routeTables", "Microsoft.Network/dnsZones", "Microsoft.Network/privateDnsZones",
        "Microsoft.Network/trafficManagerProfiles", "Microsoft.Network/frontDoors", "Microsoft.Network/FrontDoorWebApplicationFirewallPolicies",
        "Microsoft.Cdn/profiles", "Microsoft.ManagedIdentity/"
    ];

    public static (ZoneResilience Level, string Reason) Classify(TopologyResource resource)
    {
        var settings = resource.Settings;
        if (settings?.GetValueOrDefault(SettingSet.ZoneRedundant) is { } redundant)
            return redundant == "true"
                ? (ZoneResilience.ZoneRedundant, "Zone redundancy is turned on")
                : (ZoneResilience.NotZoneRedundant, "Zone redundancy is turned off");
        if (settings?.GetValueOrDefault(SettingSet.Zones) is { Length: > 0 } zones)
            return zones.Split(',', StringSplitOptions.RemoveEmptyEntries).Length > 1
                ? (ZoneResilience.ZoneRedundant, $"Spread across zones {zones.Replace(",", ", ")}")
                : (ZoneResilience.SingleZone, $"Placed in zone {zones} only");
        if (resource.Type.Equals("Microsoft.Storage/storageAccounts", StringComparison.OrdinalIgnoreCase) && resource.Sku is { } sku)
        {
            var name = sku.ToUpperInvariant();
            if (name.EndsWith("ZRS", StringComparison.Ordinal))
                return (ZoneResilience.ZoneRedundant, $"{sku} keeps copies in several zones");
            if (name.EndsWith("LRS", StringComparison.Ordinal) || name.EndsWith("GRS", StringComparison.Ordinal))
                return (ZoneResilience.NotZoneRedundant, $"{sku} keeps the primary copies in one datacenter");
        }
        if (resource.ParentId is not null)
            return (ZoneResilience.NotApplicable, "Runs where its parent resource runs");
        if (ResourceTypes.IsGovernance(resource.Type))
            return (ZoneResilience.NotApplicable, "Governs other resources and isn't placed in a zone");
        if (ZoneIndependent.Any(prefix => resource.Type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return (ZoneResilience.NotApplicable, "Spans the region or is global, so a zone outage doesn't take it down");
        return (ZoneResilience.Unknown, "No zone placement or zone redundancy setting was captured");
    }
}
