using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Explorer;

// Wording shared by the chart, inspector and report views.
internal static class Labels
{
    // Says what a comparison left out because a capture couldn't read part of Azure.
    public static string NotCompared(UncomparedChanges uncompared, int security)
    {
        var parts = new List<string>();
        if (uncompared.Resources > 0)
            parts.Add(Count(uncompared.Resources, "resource", "resources"));
        if (uncompared.Links > 0)
            parts.Add(Count(uncompared.Links, "link", "links"));
        if (security > 0)
            parts.Add(Count(security, "resource's security", "resources' security"));
        return parts.Count == 0
            ? "Some links were matched without their role names, because part of a capture couldn't be read."
            : $"Not compared: {string.Join(", ", parts)}, because part of a capture couldn't be read. They may not have changed.";

        static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";
    }

    public static string Kind(Connection link, bool removed = false) => removed ? "Removed link"
        : link.Source == EvidenceSource.Telemetry ? "Observed calls" : link.Kind switch
    {
        ConnectionKind.DataFlow => link.Source == EvidenceSource.Documentation ? "Documented flow" : "Configured data path",
        ConnectionKind.Dependency => link.Source == EvidenceSource.Documentation ? "Documented dependency" : "Azure dependency",
        ConnectionKind.Access => "Managed identity access",
        _ => "ARM reference"
    };

    public static string RelationClass(Connection link) => link.Source switch
    {
        EvidenceSource.Documentation => "documented",
        EvidenceSource.Telemetry => "observed",
        _ => link.Kind switch
        {
            ConnectionKind.DataFlow => "flow",
            ConnectionKind.Dependency => "dependency",
            ConnectionKind.Access => "access",
            _ => "azure"
        }
    };

    // "48,210 calls, 12 failed" in the viewer's number format.
    public static string Calls(CallStats stats)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var calls = $"{stats.Calls.ToString("N0", culture)} {(stats.Calls == 1 ? "call" : "calls")}";
        return stats.Failed == 0 ? calls : $"{calls}, {stats.Failed.ToString("N0", culture)} failed";
    }

    // Where a relationship's evidence comes from, as the inspector and report caption it.
    public static string EvidenceOrigin(Connection link, TelemetryWindow? window) => link.Source switch
    {
        Topology.EvidenceSource.Documentation => link.Document ?? "Documentation",
        Topology.EvidenceSource.Telemetry => window is null ? "Application Insights"
            : $"Application Insights, {Math.Max(1, (int)Math.Round((window.To - window.From).TotalDays))} days to {window.To.ToUniversalTime():dd MMM HH:mm} UTC",
        _ => link.Kind == ConnectionKind.Access ? "Azure role assignment" : "Azure configuration"
    };

    public static string Exposure(Topology.Exposure exposure) => exposure switch
    {
        Topology.Exposure.Public => "Public",
        Topology.Exposure.Restricted => "Restricted",
        Topology.Exposure.Private => "Private",
        _ => "Not determined"
    };

    public static string Severity(FindingSeverity severity) => severity.ToString();

    public static string Setting(string name) => name switch
    {
        SettingSet.PublicNetworkAccess => "Public network access",
        SettingSet.NetworkDefaultAction => "Firewall default action",
        SettingSet.HttpsOnly => "HTTPS only",
        SettingSet.MinimumTlsVersion => "Minimum TLS",
        SettingSet.AllowBlobPublicAccess => "Anonymous blob access",
        SettingSet.LocalAuthentication => "Key-based access",
        SettingSet.ExternalIngress => "External ingress",
        SettingSet.InternalEnvironment => "Internal load balancer",
        SettingSet.AdminUser => "Admin user",
        SettingSet.PrivateEndpoints => "Private endpoints",
        SettingSet.Zones => "Availability zones",
        SettingSet.ZoneRedundant => "Zone redundant",
        _ => name
    };

    public static string Resilience(ZoneResilience level) => level switch
    {
        ZoneResilience.ZoneRedundant => "Zone-redundant",
        ZoneResilience.SingleZone => "Single zone",
        ZoneResilience.NotZoneRedundant => "Not zone-redundant",
        ZoneResilience.NotApplicable => "Not applicable",
        _ => "Not determined"
    };

    public static string Category(string category) => category switch
    {
        "HighAvailability" => "Reliability",
        "OperationalExcellence" => "Operational excellence",
        _ => category
    };

    public static string Source(RecommendationSource source) =>
        source == RecommendationSource.Defender ? "Defender for Cloud" : "Azure Advisor";

    public static string? Savings(AzureRecommendation item) => item.Savings is not { } amount ? null
        : (item.SavingsPerYear ? "Saves about " : "Estimated savings ") +
            amount.ToString(amount >= 100 ? "N0" : "N2", System.Globalization.CultureInfo.CurrentCulture) +
            (item.Currency is { } currency ? " " + currency : "") + (item.SavingsPerYear ? " a year" : "");

    // Who made a change, and with which client when Azure recognised it.
    public static string Actor(ResourceChangeRecord record) => record.BySystem ? "Azure platform"
        : (record.ChangedBy is { } who && who != "Unspecified" ? who : "Unknown identity") +
            (record.ClientType is { } client && client is not ("Unspecified" or "Unknown") ? $" via {client}" : "");

    public static string Actors(IEnumerable<ResourceChangeRecord> records)
    {
        var actors = records.Where(record => !record.BySystem).Select(Actor).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (actors.Length == 0)
            return records.Any() ? "Azure platform" : "";
        return actors.Length <= 2 ? string.Join(", ", actors) : $"{actors[0]}, {actors[1]} and {actors.Length - 2} more";
    }

    public static string ChangeText(ResourceChange change) => string.Join("; ", change.Fields.Select(field => field switch
    {
        "Location" => $"Location {change.Before.Location} → {change.After.Location}",
        "SKU" => $"SKU {change.Before.Sku ?? "none"} → {change.After.Sku ?? "none"}",
        "Kind" => $"Kind {change.Before.Kind ?? "none"} → {change.After.Kind ?? "none"}",
        "Settings" => string.Join("; ", change.SettingChanges.Select(setting =>
            $"{Setting(setting.Name)} {setting.Before ?? "unset"} → {setting.After ?? "unset"}")),
        _ => $"Tags {change.Before.Tags?.ToString() ?? "none"} → {change.After.Tags?.ToString() ?? "none"}"
    }));

    public static string Trace(TraceMode mode) => mode switch
    {
        TraceMode.Impact => "Impact",
        TraceMode.Dependencies => "Dependencies",
        TraceMode.Neighbourhood => "Neighbourhood",
        _ => "Off"
    };
}
