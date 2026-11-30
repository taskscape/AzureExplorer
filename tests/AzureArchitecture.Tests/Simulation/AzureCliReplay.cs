using System.Collections.Concurrent;
using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests.Simulation;

internal sealed class AzureCliReplay
{
    public const string ManagementGroup = "mg-northstar";
    private const string CostQuery = "/providers/Microsoft.CostManagement/query?api-version=" + AzureCollector.CostQueryVersion;
    private readonly JsonElement accounts = Read("account-list.json");
    private readonly JsonElement groups = Read("group-list.json");
    private readonly JsonElement inventory = Read("resource-list.json");
    private readonly JsonElement providers = Read("provider-show.json");
    private readonly JsonElement collections = Read("rest.json");
    private readonly JsonElement costs = Read("cost-query.json");
    private readonly JsonElement graph = Read("resource-graph.json");
    private readonly JsonElement logs = Read("log-analytics.json");
    private readonly Dictionary<string, JsonElement> details = Read("resource-show.json").EnumerateArray()
        .ToDictionary(resource => resource.GetProperty("id").GetString()!, StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Requests { get; } = new();
    public CollectorOptions Options { get; init; } = new();
    public bool ResourceGraphAvailable { get; init; } = true;
    public bool CostsAvailable { get; init; } = true;
    public bool RecommendationsAvailable { get; init; } = true;
    public bool TelemetryAvailable { get; init; } = true;
    public const string LogAnalytics = "https://api.loganalytics.io";
    // Change history timestamps are relative to this moment.
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
    public int ResourceGraphPageSize { get; init; } = 8;

    public Task<AzureSnapshot> CaptureAsync(CancellationToken cancellationToken) =>
        new AzureCollector(ReadAsync, 6, Options).CollectAsync(cancellationToken);

    public bool IsResource(string id) => details.ContainsKey(id);

    public IEnumerable<string> ResourceTypes => inventory.EnumerateArray().Select(item => item.GetProperty("type").GetString()!)
        .Distinct(StringComparer.OrdinalIgnoreCase);

    public Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(string.Join(' ', arguments));
        if (arguments is ["account", "list"])
            return Task.FromResult(accounts);
        if (arguments is ["cloud", "show"])
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                name = "AzureCloud",
                endpoints = new
                {
                    resourceManager = "https://management.azure.com/", activeDirectoryResourceId = "https://management.core.windows.net/",
                    logAnalyticsResourceId = LogAnalytics
                }
            }));

        var known = accounts.EnumerateArray().Select(account => account.GetProperty("id").GetString()).ToArray();
        if (arguments is not [.., "--subscription", var subscription] || !known.Contains(subscription))
            throw new InvalidDataException("Expected the Azure CLI request to be pinned to a simulated subscription.");

        var response = arguments[..^2] switch
        {
            ["group", "list"] => InSubscription(groups, subscription),
            ["resource", "list"] => InSubscription(inventory, subscription),
            ["resource", "show", "--ids", var id] => details[id],
            ["provider", "show", "--namespace", var provider] => providers.GetProperty(provider),
            ["rest", "--method", "post", "--url", AzureCollector.ResourceGraphPath, "--body", var body] => ResourceGraph(body),
            ["rest", "--method", "post", "--url", var url, "--body", var body] when url.Split('?')[0].EndsWith(CostQuery.Split('?')[0], StringComparison.Ordinal) =>
                Cost(url, body, subscription),
            ["rest", "--method", "get", "--url", var url] => collections.GetProperty(Uri.UnescapeDataString(url)),
            ["rest", "--method", "post", "--url", var url, "--resource", LogAnalytics, "--body", var body] => LogQuery(url, body),
            _ => throw new InvalidDataException($"No replay for Azure CLI arguments: {string.Join(' ', arguments)}")
        };
        if (response.ValueKind == JsonValueKind.Null ||
            response.ValueKind == JsonValueKind.Object && response.TryGetProperty("error", out _))
            throw new InvalidOperationException("Simulated Azure CLI command failure.");

        return Task.FromResult(response);
    }

    // Resource Graph returns provider properties with each row. A resource whose detail fixture is a failure
    // is returned without properties, so the collector must read it individually.
    private JsonElement ResourceGraph(string body)
    {
        if (!ResourceGraphAvailable)
            throw new InvalidOperationException("Simulated Resource Graph failure.");
        using var request = JsonDocument.Parse(body);
        var root = request.RootElement;
        HashSet<string> subscriptions;
        if (root.TryGetProperty("managementGroups", out var managementGroups))
        {
            if (managementGroups.EnumerateArray().Select(item => item.GetString()).SingleOrDefault() != ManagementGroup)
                throw new InvalidOperationException("Simulated unknown management group.");
            subscriptions = accounts.EnumerateArray().Select(account => account.GetProperty("id").GetString()!).ToHashSet();
        }
        else
            subscriptions = root.GetProperty("subscriptions").EnumerateArray().Select(item => item.GetString()!).ToHashSet();

        var query = root.GetProperty("query").GetString();
        JsonElement[] rows = query switch
        {
            AzureCollector.ResourceGraphQuery => inventory.EnumerateArray()
                .Where(item => subscriptions.Contains(item.GetProperty("id").GetString()!.Split('/')[2]))
                .OrderBy(item => item.GetProperty("id").GetString(), StringComparer.OrdinalIgnoreCase)
                .Select(item => details.TryGetValue(item.GetProperty("id").GetString()!, out var detail) &&
                    detail.ValueKind == JsonValueKind.Object && !detail.TryGetProperty("error", out _) ? detail : item)
                .ToArray(),
            AzureCollector.ResourceGroupQuery => groups.EnumerateArray()
                .Where(item => subscriptions.Contains(item.GetProperty("id").GetString()!.Split('/')[2]))
                .OrderBy(item => item.GetProperty("id").GetString(), StringComparer.OrdinalIgnoreCase).ToArray(),
            AzureCollector.SubscriptionQuery when managementGroups.ValueKind == JsonValueKind.Array => accounts.EnumerateArray()
                .Select(account => JsonSerializer.SerializeToElement(new
                {
                    subscriptionId = account.GetProperty("id").GetString(), name = account.GetProperty("name").GetString(),
                    tenantId = account.GetProperty("tenantId").GetString(), state = account.GetProperty("state").GetString()
                })).ToArray(),
            AzureCollector.DefenderQuery => Recommendations("defender", subscriptions),
            AzureCollector.AdvisorQuery => Recommendations("advisor", subscriptions),
            var changes when changes == AzureCollector.ChangeQuery(Options.ChangeDays) => Recommendations("changes", subscriptions)
                .Select(row => JsonSerializer.SerializeToElement(new
                {
                    id = row.GetProperty("id").GetString(), resourceId = row.GetProperty("resourceId").GetString(),
                    changedAt = Now.AddHours(-row.GetProperty("hoursAgo").GetInt32()).ToString("O"),
                    changeType = row.GetProperty("changeType").GetString(), changedBy = row.GetProperty("changedBy").GetString(),
                    changedByType = row.GetProperty("changedByType").GetString(), clientType = row.GetProperty("clientType").GetString(),
                    operation = row.GetProperty("operation").GetString(), changes = row.GetProperty("changes")
                })).ToArray(),
            _ => throw new InvalidDataException("Unexpected Resource Graph query.")
        };

        var options = root.GetProperty("options");
        var offset = options.TryGetProperty("$skipToken", out var token) ? int.Parse(token.GetString()!["offset-".Length..]) : 0;
        var page = rows.Skip(offset).Take(ResourceGraphPageSize).ToArray();
        var next = offset + page.Length;
        var result = new Dictionary<string, object?> { ["totalRecords"] = rows.Length, ["count"] = page.Length, ["data"] = page };
        if (next < rows.Length)
            result["$skipToken"] = $"offset-{next}";
        return JsonSerializer.SerializeToElement(result);
    }

    // Defender, Advisor and change history rows for the requested subscriptions, as Resource Graph scopes them.
    private JsonElement[] Recommendations(string table, HashSet<string> subscriptions)
    {
        if (!RecommendationsAvailable)
            throw new InvalidOperationException("Simulated Resource Graph refusal for " + table + ".");
        return graph.GetProperty(table).EnumerateArray()
            .Where(row => subscriptions.Contains(row.GetProperty("resourceId").GetString()!.Split('/')[2])).ToArray();
    }

    // A resource-scoped Log Analytics query against a workspace: the summarised Application Insights calls.
    private JsonElement LogQuery(string url, string body)
    {
        if (!TelemetryAvailable)
            throw new InvalidOperationException("Simulated Log Analytics refusal.");
        const string prefix = LogAnalytics + "/v1", suffix = "/query";
        using var request = JsonDocument.Parse(body);
        if (!url.StartsWith(prefix + "/subscriptions/", StringComparison.Ordinal) || !url.EndsWith(suffix, StringComparison.Ordinal) ||
            request.RootElement.GetProperty("query").GetString() != ObservedCalls.Query(Options.TelemetryDays))
            throw new InvalidDataException("Unexpected Log Analytics query.");
        return logs.GetProperty(Uri.UnescapeDataString(url[prefix.Length..^suffix.Length]));
    }

    private JsonElement Cost(string url, string body, string subscription)
    {
        if (!CostsAvailable)
            throw new InvalidOperationException("Simulated Cost Management refusal.");
        using var request = JsonDocument.Parse(body);
        var dataset = request.RootElement.GetProperty("dataset");
        if (request.RootElement.GetProperty("type").GetString() != "ActualCost" ||
            dataset.GetProperty("grouping")[0].GetProperty("name").GetString() != "ResourceId" ||
            !url.StartsWith($"/subscriptions/{subscription}/", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected Cost Management query.");
        return costs.GetProperty(Uri.UnescapeDataString(url));
    }

    private static JsonElement InSubscription(JsonElement items, string subscription) => JsonSerializer.SerializeToElement(
        items.EnumerateArray().Where(item => item.GetProperty("id").GetString()!.Split('/')[2] == subscription).ToArray());

    private static JsonElement Read(string file) => FixtureFiles.ReadJson(Path.Combine("AzureCli", file));
}
