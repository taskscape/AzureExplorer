using System.Collections.Concurrent;
using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests.Simulation;

internal sealed class AzureCliReplay
{
    private readonly JsonElement accounts = Read("account-list.json");
    private readonly JsonElement groups = Read("group-list.json");
    private readonly JsonElement inventory = Read("resource-list.json");
    private readonly JsonElement providers = Read("provider-show.json");
    private readonly JsonElement collections = Read("rest.json");
    private readonly Dictionary<string, JsonElement> details = Read("resource-show.json").EnumerateArray()
        .ToDictionary(resource => resource.GetProperty("id").GetString()!, StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Requests { get; } = new();
    public CollectorOptions Options { get; init; } = new();
    public bool ResourceGraphAvailable { get; init; } = true;
    public int ResourceGraphPageSize { get; init; } = 8;

    public Task<AzureSnapshot> CaptureAsync(CancellationToken cancellationToken) =>
        new AzureCollector(ReadAsync, 6, Options).CollectAsync(cancellationToken);

    public Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(string.Join(' ', arguments));
        if (arguments is ["account", "list"])
            return Task.FromResult(accounts);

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
            ["rest", "--method", "get", "--url", var url] => collections.GetProperty(Uri.UnescapeDataString(url)),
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
        var subscriptions = request.RootElement.GetProperty("subscriptions").EnumerateArray().Select(item => item.GetString()!).ToHashSet();
        if (request.RootElement.GetProperty("query").GetString() != AzureCollector.ResourceGraphQuery)
            throw new InvalidDataException("Unexpected Resource Graph query.");
        var options = request.RootElement.GetProperty("options");
        var offset = options.TryGetProperty("$skipToken", out var token) ? int.Parse(token.GetString()!["offset-".Length..]) : 0;

        var rows = inventory.EnumerateArray()
            .Where(item => subscriptions.Contains(item.GetProperty("id").GetString()!.Split('/')[2]))
            .OrderBy(item => item.GetProperty("id").GetString(), StringComparer.OrdinalIgnoreCase)
            .Select(item => details.TryGetValue(item.GetProperty("id").GetString()!, out var detail) &&
                detail.ValueKind == JsonValueKind.Object && !detail.TryGetProperty("error", out _) ? detail : item)
            .ToArray();
        var page = rows.Skip(offset).Take(ResourceGraphPageSize).ToArray();
        var next = offset + page.Length;
        var result = new Dictionary<string, object?> { ["totalRecords"] = rows.Length, ["count"] = page.Length, ["data"] = page };
        if (next < rows.Length)
            result["$skipToken"] = $"offset-{next}";
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement InSubscription(JsonElement items, string subscription) => JsonSerializer.SerializeToElement(
        items.EnumerateArray().Where(item => item.GetProperty("id").GetString()!.Split('/')[2] == subscription).ToArray());

    private static JsonElement Read(string file) => FixtureFiles.ReadJson(Path.Combine("AzureCli", file));
}
