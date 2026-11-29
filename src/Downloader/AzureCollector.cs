using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Downloader;

internal sealed class AzureCollector(AzureCli cli, int parallelism)
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static readonly IReadOnlyDictionary<string, string[]> ChildCollections =
        new Dictionary<string, string[]>(Ids)
        {
            ["Microsoft.Web/sites"] = ["slots"],
            ["Microsoft.Sql/servers"] = ["databases", "elasticPools"],
            ["Microsoft.Storage/storageAccounts"] = ["blobServices", "fileServices", "queueServices", "tableServices"],
            ["Microsoft.Storage/storageAccounts/blobServices"] = ["containers"],
            ["Microsoft.Storage/storageAccounts/fileServices"] = ["shares"],
            ["Microsoft.Storage/storageAccounts/queueServices"] = ["queues"],
            ["Microsoft.Storage/storageAccounts/tableServices"] = ["tables"],
            ["Microsoft.ServiceBus/namespaces"] = ["queues", "topics"],
            ["Microsoft.ServiceBus/namespaces/topics"] = ["subscriptions"],
            ["Microsoft.EventHub/namespaces"] = ["eventhubs"],
            ["Microsoft.EventHub/namespaces/eventhubs"] = ["consumerGroups"],
            ["Microsoft.DocumentDB/databaseAccounts"] = ["sqlDatabases", "mongodbDatabases"],
            ["Microsoft.DocumentDB/databaseAccounts/sqlDatabases"] = ["containers"],
            ["Microsoft.DocumentDB/databaseAccounts/mongodbDatabases"] = ["collections"],
            ["Microsoft.CognitiveServices/accounts"] = ["deployments"],
            ["Microsoft.Communication/emailServices"] = ["domains"],
            ["Microsoft.Network/virtualNetworks"] = ["subnets", "virtualNetworkPeerings"],
            ["Microsoft.Cdn/profiles"] = ["afdEndpoints", "originGroups"],
            ["Microsoft.Cdn/profiles/afdEndpoints"] = ["routes"],
            ["Microsoft.Cdn/profiles/originGroups"] = ["origins"],
            ["Microsoft.App/containerApps"] = ["revisions"]
        };

    public async Task<Snapshot> CollectAsync(CancellationToken cancellationToken)
    {
        var account = await cli.ReadAsync(cancellationToken, "account", "show");
        var subscriptionId = GetString(account, "id");
        if (!Guid.TryParse(subscriptionId, out _))
            throw new InvalidOperationException("Azure CLI did not report a default subscription ID.");

        var groupsTask = cli.ReadAsync(cancellationToken, "group", "list", "--subscription", subscriptionId);
        var inventoryTask = cli.ReadAsync(cancellationToken, "resource", "list", "--subscription", subscriptionId);
        await Task.WhenAll(groupsTask, inventoryTask);

        var groups = (await groupsTask).EnumerateArray()
            .Select(group => new ResourceGroup(GetString(group, "name"), GetString(group, "location")))
            .OrderBy(group => group.Name, Ids).ToArray();
        var inventory = (await inventoryTask).EnumerateArray().ToArray();
        var details = new ConcurrentDictionary<string, JsonElement>(Ids);
        var notices = new ConcurrentBag<string>();
        var versions = new ConcurrentDictionary<string, Lazy<Task<Dictionary<string, string>>>>(Ids);
        var alerts = new ConcurrentDictionary<string, Lazy<Task<Dictionary<string, JsonElement>>>>(Ids);
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };

        await Parallel.ForEachAsync(inventory, options, async (item, token) =>
        {
            if (!TryResource(item, out var resource))
            {
                notices.Add("Azure returned a resource with an unsupported identifier.");
                return;
            }

            try
            {
                details[resource.Id] = await cli.ReadAsync(token, "resource", "show", "--ids", resource.Id,
                    "--subscription", subscriptionId);
            }
            catch (InvalidOperationException)
            {
                if (resource.Type.Equals("Microsoft.Insights/activityLogAlerts", StringComparison.OrdinalIgnoreCase))
                {
                    var scope = resource.Id[..resource.Id.LastIndexOf("/providers/", StringComparison.OrdinalIgnoreCase)];
                    var inScope = await alerts.GetOrAdd(scope, key => new Lazy<Task<Dictionary<string, JsonElement>>>(
                        () => ReadAlertsAsync(key, subscriptionId, cancellationToken))).Value;
                    if (inScope.TryGetValue(resource.Id, out var listedAlert))
                    {
                        details[resource.Id] = listedAlert;
                        return;
                    }
                }
                details[resource.Id] = item;
                notices.Add($"Azure details unavailable for {resource.Name} ({resource.Type}).");
            }
        });

        var expanded = new HashSet<string>(Ids);
        while (true)
        {
            var pending = details.Values.Select(item => TryResource(item, out var resource) ? resource : null)
                .OfType<AzureResource>().Where(r => ChildCollections.ContainsKey(r.Type) && expanded.Add(r.Id)).ToArray();
            if (pending.Length == 0)
                break;

            await Parallel.ForEachAsync(pending, options, async (parent, token) =>
            {
                foreach (var collection in ChildCollections[parent.Type])
                {
                    try
                    {
                        var provider = parent.Type.Split('/')[0];
                        string version;
                        if (parent.Type.Equals("Microsoft.CognitiveServices/accounts", StringComparison.OrdinalIgnoreCase))
                        {
                            // Foundry's deployments List operation is not always advertised by provider metadata.
                            version = "2025-06-01";
                        }
                        else
                        {
                            var apiVersions = await versions.GetOrAdd(provider, key => new Lazy<Task<Dictionary<string, string>>>(
                                () => ReadProviderVersionsAsync(key, subscriptionId, cancellationToken))).Value;
                            if (!apiVersions.TryGetValue(parent.Type[(provider.Length + 1)..] + "/" + collection, out version!))
                                throw new InvalidOperationException("No ARM API version available.");
                        }

                        await ReadChildrenAsync(parent, collection, version, subscriptionId, details, token);
                    }
                    catch (Exception error) when (error is InvalidOperationException or JsonException)
                    {
                        notices.Add($"Azure collection {collection} unavailable for {parent.Name} ({parent.Type}).");
                    }
                }
            });
        }

        return Project(GetString(account, "name"), subscriptionId, groups, details.Values, notices);
    }

    private async Task<Dictionary<string, string>> ReadProviderVersionsAsync(
        string provider, string subscription, CancellationToken cancellationToken)
    {
        var metadata = await cli.ReadAsync(cancellationToken, "provider", "show", "--namespace", provider,
            "--subscription", subscription);
        var result = new Dictionary<string, string>(Ids);
        foreach (var type in Value(metadata, "resourceTypes").EnumerateArray())
        {
            var versions = Value(type, "apiVersions").EnumerateArray().Select(item => item.GetString()!)
                .Where(version => !string.IsNullOrEmpty(version)).OrderDescending(StringComparer.Ordinal).ToArray();
            var version = versions.FirstOrDefault(version => version.Length == 10) ?? versions.FirstOrDefault();
            if (version is not null)
                result[GetString(type, "resourceType")] = version;
        }
        return result;
    }

    private async Task ReadChildrenAsync(AzureResource parent, string collection, string version,
        string subscription, ConcurrentDictionary<string, JsonElement> details, CancellationToken cancellationToken)
    {
        await foreach (var child in ReadCollectionAsync(parent.Id + "/" + collection, version, subscription, cancellationToken))
        {
            if (TryResource(child, out var resource) && resource.Id.StartsWith(parent.Id + "/", StringComparison.OrdinalIgnoreCase))
                details.TryAdd(resource.Id, child);
        }
    }

    private async Task<Dictionary<string, JsonElement>> ReadAlertsAsync(
        string scope, string subscription, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, JsonElement>(Ids);
        try
        {
            await foreach (var alert in ReadCollectionAsync(scope + "/providers/Microsoft.Insights/activityLogAlerts",
                "2020-10-01", subscription, cancellationToken))
                result[GetString(alert, "id")] = alert;
        }
        catch (InvalidOperationException)
        {
            // Keep any pages already returned. The caller reports an unavailable alert if its ID was not returned.
        }
        return result;
    }

    private async IAsyncEnumerable<JsonElement> ReadCollectionAsync(string armPath, string version,
        string subscription, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var path = string.Join('/', armPath.Split('/').Select(Uri.EscapeDataString));
        string? next = path + "?api-version=" + Uri.EscapeDataString(version);
        var pages = new HashSet<string>(StringComparer.Ordinal);
        while (next is not null)
        {
            if (!pages.Add(next))
                throw new InvalidOperationException("Repeated ARM continuation URL.");

            var page = await cli.ReadAsync(cancellationToken, "rest", "--method", "get", "--url", next,
                "--subscription", subscription);
            if (Value(page, "value") is not { ValueKind: JsonValueKind.Array } children)
                throw new InvalidOperationException("Unexpected ARM collection response.");
            foreach (var child in children.EnumerateArray())
                yield return child;

            var link = GetString(page, "nextLink");
            next = null;
            if (link.Length == 0)
                continue;
            if (!Uri.TryCreate(link, UriKind.Absolute, out var continuation) ||
                !Uri.UnescapeDataString(continuation.AbsolutePath).Equals(Uri.UnescapeDataString(path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected ARM continuation URL.");
            next = continuation.PathAndQuery;
        }
    }

    private static Snapshot Project(string subscription, string subscriptionId, ResourceGroup[] groups,
        IEnumerable<JsonElement> details, IEnumerable<string> notices)
    {
        var resources = new Dictionary<string, AzureResource>(Ids);
        var connections = new List<Connection>();
        var inventory = details.Select(item => (Item: item, Resource: TryResource(item, out var r) ? r : null))
            .Where(entry => entry.Resource is not null).ToArray();

        foreach (var (_, resource) in inventory)
            resources[resource!.Id] = resource;

        foreach (var (item, resource) in inventory)
        {
            var owner = resource!;
            Walk(Value(item, "properties"), owner, "properties", resources, connections);
            Walk(Value(item, "managedBy"), owner, "managedBy", resources, connections);
            Walk(Value(item, "identity"), owner, "identity", resources, connections);
        }

        foreach (var id in connections.SelectMany(connection => new[] { connection.To, connection.From }).Distinct(Ids))
        {
            if (!resources.ContainsKey(id) && ArmId.TryParse(id, out var target))
                resources[id] = target with { External = true };
        }

        var projected = connections
            .GroupBy(c => (From: c.From.ToUpperInvariant(), To: c.To.ToUpperInvariant(), c.Kind, c.Channel, c.Evidence))
            .Select(group => group.First()).OrderBy(c => c.From, Ids).ThenBy(c => c.To, Ids)
            .ThenBy(c => c.Evidence, StringComparer.Ordinal).ToArray();
        return new Snapshot(Snapshot.CurrentVersion, DateTimeOffset.UtcNow, subscription, subscriptionId, groups,
            resources.Values.OrderBy(r => r.Id, Ids).ToArray(), projected,
            notices.Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    private static void Walk(JsonElement value, AzureResource owner, string path,
        Dictionary<string, AzureResource> resources, List<Connection> connections)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (TryResource(value, out var child) && Value(value, "name").ValueKind == JsonValueKind.String &&
                    child.Id.StartsWith(owner.Id + "/", StringComparison.OrdinalIgnoreCase))
                {
                    if (!resources.TryGetValue(child.Id, out var existing))
                        resources[child.Id] = child with { Location = child.Location.Length == 0 ? owner.Location : child.Location };
                    owner = existing ?? resources[child.Id];
                    Walk(Value(value, "properties"), owner, "properties", resources, connections);
                    return;
                }

                foreach (var property in value.EnumerateObject())
                {
                    if (path.Equals("identity.userAssignedIdentities", StringComparison.OrdinalIgnoreCase))
                        AddReference(owner, property.Name, path, connections);
                    else if (!SensitiveContainer(property.Name))
                        Walk(property.Value, owner, path + "." + property.Name, resources, connections);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    Walk(item, owner, path + "[]", resources, connections);
                break;
            case JsonValueKind.String:
                AddReference(owner, value.GetString()!, path, connections);
                break;
        }
    }

    private static bool SensitiveContainer(string name) =>
        name.Equals("tags", StringComparison.OrdinalIgnoreCase) ||
        new[] { "password", "secret", "connectionString", "credential", "appSettings", "environmentVariables", "token" }
            .Any(fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static void AddReference(AzureResource from, string value, string path, List<Connection> connections)
    {
        if (!ArmId.TryParse(value, out var to) || Ids.Equals(from.Id, to.Id) || Ids.Equals(from.ParentId, to.Id) ||
            // These collections are reverse references from network objects to their consumers.
            path.StartsWith("properties.ipConfigurations[]", StringComparison.OrdinalIgnoreCase) &&
                from.Type.EndsWith("/subnets", StringComparison.OrdinalIgnoreCase))
            return;

        var key = path.ToLowerInvariant();
        var (kind, channel) = key switch
        {
            "properties.workspaceresourceid"
                when from.Type.Equals("Microsoft.Insights/components", StringComparison.OrdinalIgnoreCase)
                => (ConnectionKind.DataFlow, "Application telemetry → Log Analytics"),
            "properties.linkeddomains[]" => (ConnectionKind.Dependency, "Linked email domain"),
            "properties.serverfarmid" => (ConnectionKind.Dependency, "App Service hosting"),
            "properties.environmentid" or "properties.managedenvironmentid" => (ConnectionKind.Dependency, "Container Apps hosting"),
            "identity.userassignedidentities" => (ConnectionKind.Dependency, "Managed identity"),
            "properties.remotevirtualnetwork.id" => (ConnectionKind.DataFlow, "VNet peering"),
            "properties.subnet.id" or "properties.virtualnetworksubnetid" => (ConnectionKind.Dependency, "Subnet attachment"),
            "properties.networksecuritygroup.id" => (ConnectionKind.Dependency, "Network security policy"),
            "properties.routetable.id" => (ConnectionKind.Dependency, "Route table"),
            "properties.storageprofile.osdisk.manageddisk.id" or "properties.storageprofile.datadisks[].manageddisk.id"
                => (ConnectionKind.Dependency, "Managed disk attachment"),
            _ when key.Contains(".networkinterfaces[].id") => (ConnectionKind.Dependency, "Network interface attachment"),
            _ when key.Contains(".privatelinkserviceid") => (ConnectionKind.DataFlow, "Private Link"),
            _ when key.EndsWith(".subnet.id") => (ConnectionKind.Dependency, "Subnet attachment"),
            _ when key.Contains(".actiongroup") && to.Type.Equals("Microsoft.Insights/actionGroups", StringComparison.OrdinalIgnoreCase)
                => (ConnectionKind.DataFlow, "Alert notification"),
            _ when key.EndsWith(".dependson[]") => (ConnectionKind.Dependency, "Explicit dependency"),
            _ => (ConnectionKind.Reference, "ARM resource reference")
        };
        connections.Add(new Connection(from.Id, to.Id, kind, channel, EvidenceSource.Azure, path));
    }

    private static bool TryResource(JsonElement item, out AzureResource resource)
    {
        if (!ArmId.TryParse(GetString(item, "id"), out resource))
            return false;
        resource = resource with
        {
            Location = GetString(item, "location"),
            Kind = Value(item, "kind").ValueKind == JsonValueKind.String ? GetString(item, "kind") : null,
            Sku = Value(Value(item, "sku"), "name").ValueKind == JsonValueKind.String
                ? GetString(Value(item, "sku"), "name") : null
        };
        return true;
    }

    private static string GetString(JsonElement item, string property) =>
        Value(item, property) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    private static JsonElement Value(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value : default;
}
