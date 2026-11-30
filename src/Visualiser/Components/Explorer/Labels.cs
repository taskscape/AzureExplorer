using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Components.Explorer;

// Wording shared by the chart, inspector and report views.
internal static class Labels
{
    public static string Kind(Connection link, bool removed = false) => removed ? "Removed link" : link.Kind switch
    {
        ConnectionKind.DataFlow => link.Source == EvidenceSource.Documentation ? "Documented flow" : "Configured data path",
        ConnectionKind.Dependency => link.Source == EvidenceSource.Documentation ? "Documented dependency" : "Azure dependency",
        ConnectionKind.Access => "Managed identity access",
        _ => "ARM reference"
    };

    public static string RelationClass(Connection link) => link.Source == EvidenceSource.Documentation ? "documented" : link.Kind switch
    {
        ConnectionKind.DataFlow => "flow",
        ConnectionKind.Dependency => "dependency",
        ConnectionKind.Access => "access",
        _ => "azure"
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
        SettingSet.AdminUser => "Admin user",
        SettingSet.PrivateEndpoints => "Private endpoints",
        _ => name
    };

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
