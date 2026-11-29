using System.Collections.Concurrent;
using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests.Simulation;

internal sealed class AzureCliReplay
{
    private readonly JsonElement account = Read("account-show.json");
    private readonly JsonElement groups = Read("group-list.json");
    private readonly JsonElement inventory = Read("resource-list.json");
    private readonly JsonElement providers = Read("provider-show.json");
    private readonly JsonElement collections = Read("rest.json");
    private readonly Dictionary<string, JsonElement> details = Read("resource-show.json").EnumerateArray()
        .ToDictionary(resource => resource.GetProperty("id").GetString()!, StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Requests { get; } = new();

    public Task<AzureSnapshot> CaptureAsync(CancellationToken cancellationToken) =>
        new AzureCollector(ReadAsync, 6).CollectAsync(cancellationToken);

    public Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(string.Join(' ', arguments));
        if (arguments is ["account", "show"])
            return Task.FromResult(account);

        if (arguments is not [.., "--subscription", var subscription] || subscription != account.GetProperty("id").GetString())
            throw new InvalidDataException("Expected the Azure CLI request to be pinned to the simulated subscription.");

        var response = arguments[..^2] switch
        {
            ["group", "list"] => groups,
            ["resource", "list"] => inventory,
            ["resource", "show", "--ids", var id] => details[id],
            ["provider", "show", "--namespace", var provider] => providers.GetProperty(provider),
            ["rest", "--method", "get", "--url", var url] => collections.GetProperty(Uri.UnescapeDataString(url)),
            _ => throw new InvalidDataException($"No replay for Azure CLI arguments: {string.Join(' ', arguments)}")
        };
        if (response.ValueKind == JsonValueKind.Null ||
            response.ValueKind == JsonValueKind.Object && response.TryGetProperty("error", out _))
            throw new InvalidOperationException("Simulated Azure CLI command failure.");

        return Task.FromResult(response);
    }

    private static JsonElement Read(string file) => FixtureFiles.ReadJson(Path.Combine("AzureCli", file));
}
