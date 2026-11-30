namespace AzureArchitecture.Topology;

public enum ZoneResilience { Unknown, NotZoneRedundant, SingleZone, ZoneRedundant }

// Classifies how a resource survives the loss of one availability zone. Like exposure, it is reported only from
// explicit evidence: the zones the resource is placed in, the service's zone redundancy setting, or a storage
// SKU. A resource without any of them is not determined.
public static class ResilienceReview
{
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
        return (ZoneResilience.Unknown, "No zone placement or zone redundancy setting was captured");
    }
}
