using System.Text.Json;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Collector;

// One summarised row of Application Insights dependency telemetry: the reporting component, the caller's cloud role
// name, the dependency type and target as the SDK recorded them, and how many calls there were.
public sealed record DependencyRow(string Component, string Role, string Type, string Target, long Calls, long Failed);

// Turns the calls Application Insights recorded into links between captured resources. A caller is found by its
// cloud role name, which App Service, Functions and Container Apps set to the resource name, and a target by the
// Azure host name it was called on. Targets that aren't captured resources are only counted: they can be any host
// or IP address, so they are never kept.
//
// An app that isn't a captured Azure resource, such as one hosted elsewhere or in another subscription, is drawn as
// the Application Insights resource it reports to. Its role name isn't kept, because outside Azure it can default to
// a machine name. Only the number of such apps is.
public static class ObservedCalls
{
    public const int MaximumDays = 30;
    public const int MaximumRows = 5000;
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    private static readonly string[] Callers =
    [
        "Microsoft.Web/sites", "Microsoft.App/containerApps", "Microsoft.App/jobs", "Microsoft.Compute/virtualMachines",
        "Microsoft.Compute/virtualMachineScaleSets", "Microsoft.ContainerInstance/containerGroups", "Microsoft.Logic/workflows"
    ];

    // Azure service host names, as <resource name>.<suffix>, possibly with a privatelink label or a region in between.
    private static readonly (string Suffix, string[] Types)[] Hosts =
    [
        ("database.windows.net", ["Microsoft.Sql/servers"]),
        ("servicebus.windows.net", ["Microsoft.ServiceBus/namespaces", "Microsoft.EventHub/namespaces"]),
        ("blob.core.windows.net", ["Microsoft.Storage/storageAccounts"]),
        ("queue.core.windows.net", ["Microsoft.Storage/storageAccounts"]),
        ("table.core.windows.net", ["Microsoft.Storage/storageAccounts"]),
        ("file.core.windows.net", ["Microsoft.Storage/storageAccounts"]),
        ("dfs.core.windows.net", ["Microsoft.Storage/storageAccounts"]),
        ("vault.azure.net", ["Microsoft.KeyVault/vaults"]),
        ("documents.azure.com", ["Microsoft.DocumentDB/databaseAccounts"]),
        ("redis.cache.windows.net", ["Microsoft.Cache/Redis"]),
        ("redis.azure.net", ["Microsoft.Cache/redisEnterprise"]),
        ("azurewebsites.net", ["Microsoft.Web/sites"]),
        ("azurecontainerapps.io", ["Microsoft.App/containerApps"]),
        ("azurecr.io", ["Microsoft.ContainerRegistry/registries"]),
        ("openai.azure.com", ["Microsoft.CognitiveServices/accounts"]),
        ("cognitiveservices.azure.com", ["Microsoft.CognitiveServices/accounts"]),
        ("services.ai.azure.com", ["Microsoft.CognitiveServices/accounts"]),
        ("search.windows.net", ["Microsoft.Search/searchServices"]),
        ("azure-api.net", ["Microsoft.ApiManagement/service"]),
        ("postgres.database.azure.com", ["Microsoft.DBforPostgreSQL/flexibleServers", "Microsoft.DBforPostgreSQL/servers"]),
        ("mysql.database.azure.com", ["Microsoft.DBforMySQL/flexibleServers", "Microsoft.DBforMySQL/servers"]),
        ("eventgrid.azure.net", ["Microsoft.EventGrid/topics", "Microsoft.EventGrid/domains", "Microsoft.EventGrid/namespaces"]),
        ("azconfig.io", ["Microsoft.AppConfiguration/configurationStores"]),
        ("signalr.net", ["Microsoft.SignalRService/signalR"]),
        ("webpubsub.azure.com", ["Microsoft.SignalRService/webPubSub"]),
        ("azure-devices.net", ["Microsoft.Devices/IotHubs"])
    ];

    // Where the entity after the host, such as a database or a queue, lives below the target resource.
    private static readonly Dictionary<string, string[]> Entities = new(Ids)
    {
        ["Microsoft.Sql/servers"] = ["databases"],
        ["Microsoft.ServiceBus/namespaces"] = ["queues", "topics"],
        ["Microsoft.EventHub/namespaces"] = ["eventhubs"],
        ["Microsoft.DocumentDB/databaseAccounts"] = ["sqlDatabases"]
    };

    // Calls per component, caller, dependency type and target. Data and Name, which can hold SQL statements and URLs,
    // are never read.
    public static string Query(int days) =>
        $"AppDependencies | where TimeGenerated > ago({Math.Clamp(days, 1, MaximumDays)}d) " +
        "| summarize Calls = sum(ItemCount), Failed = sumif(ItemCount, Success == false) " +
        "by Component = tostring(_ResourceId), Role = AppRoleName, Type = DependencyType, Target " +
        $"| top {MaximumRows} by Calls desc";

    // Log Analytics answers 200 OK with the rows it could read and an error with the code PartialError when part of a
    // query failed, for example because a result limit was reached. Returns the most specific code it gives, or null for
    // a complete result. Only codes are read: the error's messages can quote the query or the data.
    public static string? PartialError(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("error", out var error) ||
            error.ValueKind != JsonValueKind.Object)
            return null;
        var detail = error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array
            ? details.EnumerateArray().Select(item => Code(item, "innererror") ?? Code(item, null)).FirstOrDefault(code => code is not null)
            : null;
        return detail ?? Code(error, null) ?? "PartialError";

        static string? Code(JsonElement item, string? inner)
        {
            if (inner is not null)
                item = item.ValueKind == JsonValueKind.Object && item.TryGetProperty(inner, out var nested) ? nested : default;
            return item.ValueKind == JsonValueKind.Object && item.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? AzureRequestException.SafeCode(code.GetString()) : null;
        }
    }

    public static IEnumerable<DependencyRow> ReadRows(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("tables", out var tables) ||
            tables.ValueKind != JsonValueKind.Array || tables.GetArrayLength() == 0)
            throw new InvalidOperationException("Unexpected Log Analytics response.");
        var table = tables[0];
        var names = table.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("name").GetString() ?? "").ToList();
        int Column(string name) => names.FindIndex(item => item.Equals(name, StringComparison.OrdinalIgnoreCase)) is var index and >= 0
            ? index : throw new InvalidOperationException("Unexpected Log Analytics columns.");
        var (component, role, type, target, calls, failed) =
            (Column("Component"), Column("Role"), Column("Type"), Column("Target"), Column("Calls"), Column("Failed"));
        foreach (var row in table.GetProperty("rows").EnumerateArray())
        {
            var cells = row.EnumerateArray().ToArray();
            if (cells.Length != names.Count)
                continue;
            yield return new DependencyRow(Text(cells[component]), Text(cells[role]), Text(cells[type]), Text(cells[target]),
                Count(cells[calls]), Count(cells[failed]));
        }

        static string Text(JsonElement cell) => cell.ValueKind == JsonValueKind.String ? cell.GetString()!.Trim() : "";
        static long Count(JsonElement cell) => cell.ValueKind == JsonValueKind.Number && cell.TryGetInt64(out var value) && value > 0 ? value : 0;
    }

    // The host and the entity after it: "tcp:sql-a.database.windows.net,1433 | orders" gives sql-a.database.windows.net
    // and orders, "sb://bus.servicebus.windows.net/ | deliveries" gives bus.servicebus.windows.net and deliveries.
    public static (string Host, string? Entity) ParseTarget(string target)
    {
        var parts = target.Split('|', 2);
        var address = parts[0].Trim();
        var entity = parts.Length > 1 && parts[1].Trim() is { Length: > 0 } named ? named : null;
        if (address.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0)
            address = address[(scheme + 3)..];
        if (address.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            address = address[4..];
        if (address.IndexOf('/') is var slash and >= 0)
        {
            entity ??= address[(slash + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            address = address[..slash];
        }
        address = address.Split(',')[0];
        if (address.Count(c => c == ':') == 1)
            address = address[..address.IndexOf(':')];
        return (address.Trim().TrimEnd('.').ToLowerInvariant(), entity);
    }

    // Links from each matched caller to each matched target, with the calls summed, and the number of calls that
    // couldn't be matched to captured resources on both ends.
    public static (Connection[] Links, long Unmatched) Match(IEnumerable<DependencyRow> rows, IReadOnlyCollection<TopologyResource> resources)
    {
        var byId = resources.DistinctBy(resource => resource.Id, Ids).ToDictionary(resource => resource.Id, Ids);
        var callers = resources.Where(resource => !resource.External && Callers.Contains(resource.Type, Ids)).ToLookup(resource => resource.Name, Ids);
        var targets = resources.Where(resource => Hosts.Any(host => host.Types.Contains(resource.Type, Ids)))
            .ToLookup(resource => resource.Name, Ids);
        var totals = new Dictionary<(string From, string To, string Channel), (long Calls, long Failed, SortedSet<string> Components)>();
        // The role names behind each link drawn from an Application Insights resource, counted and then dropped.
        var outside = new Dictionary<(string From, string To, string Channel), HashSet<string>>();
        long unmatched = 0;

        foreach (var row in rows)
        {
            // Some SDKs report the host name as the role, such as orders-api.azurewebsites.net.
            var caller = Pick(callers[row.Role], row.Component) ??
                (row.Role.Contains('.') ? Pick(callers[row.Role[..row.Role.IndexOf('.')]], row.Component) : null);
            var target = FindTarget(row.Target);
            var reporter = caller is null && target is not null && byId.GetValueOrDefault(row.Component) is { External: false } component &&
                Ids.Equals(component.Type, "Microsoft.Insights/components") ? component : null;
            if (caller is null && reporter is null || target is null)
            {
                unmatched += row.Calls;
                continue;
            }
            var from = (caller ?? reporter)!;
            if (Ids.Equals(from.Id, target.Id) || target.Id.StartsWith(from.Id + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            var key = (from.Id, target.Id, (row.Type.Length > 0 ? row.Type : "Dependency") + " calls");
            var (calls, failed, components) = totals.GetValueOrDefault(key, (0, 0, new SortedSet<string>(Ids)));
            components.Add(byId.GetValueOrDefault(row.Component)?.Name ?? row.Component.Split('/')[^1]);
            totals[key] = (calls + row.Calls, failed + Math.Min(row.Failed, row.Calls), components);
            if (reporter is not null)
                (outside.TryGetValue(key, out var roles) ? roles : outside[key] = new HashSet<string>(Ids)).Add(row.Role);
        }

        var links = totals.Select(entry => new Connection(entry.Key.From, entry.Key.To, ConnectionKind.Dependency, entry.Key.Channel,
                EvidenceSource.Telemetry, "Application Insights " + string.Join(", ", entry.Value.Components) +
                (outside.TryGetValue(entry.Key, out var roles) ? OutsideApps(roles.Count) : ""), null,
                new CallStats(entry.Value.Calls, entry.Value.Failed)))
            .OrderBy(link => link.From, Ids).ThenBy(link => link.To, Ids).ThenBy(link => link.Channel, StringComparer.Ordinal).ToArray();
        return (links, unmatched);

        TopologyResource? FindTarget(string value)
        {
            var (host, entity) = ParseTarget(value);
            var dot = host.IndexOf('.');
            if (dot <= 0)
                return null;
            var name = host[..dot];
            foreach (var (suffix, types) in Hosts.Where(entry => host.EndsWith("." + entry.Suffix, StringComparison.Ordinal)))
            {
                if (Pick(targets[name].Where(resource => types.Contains(resource.Type, Ids)), null) is not { } found)
                    continue;
                if (entity is not null && Entities.TryGetValue(found.Type, out var collections))
                {
                    foreach (var collection in collections)
                    {
                        if (byId.TryGetValue($"{found.Id}/{collection}/{entity}", out var child))
                            return child;
                    }
                }
                return found;
            }
            return null;
        }
    }

    public static string OutsideApps(int count) => count == 1
        ? ", from an app not matched to a captured Azure resource"
        : $", from {count} apps not matched to captured Azure resources";

    // A single candidate, or the only one in the reporting component's subscription. Captured resources win over references.
    private static TopologyResource? Pick(IEnumerable<TopologyResource> candidates, string? component)
    {
        var list = candidates.ToArray();
        if (list.Count(resource => !resource.External) is > 0 and var captured && captured < list.Length)
            list = list.Where(resource => !resource.External).ToArray();
        if (list.Length > 1 && component is not null)
            list = list.Where(resource => Ids.Equals(resource.SubscriptionId, ArmScope.SubscriptionOf(component))).ToArray();
        return list.Length == 1 ? list[0] : null;
    }
}
