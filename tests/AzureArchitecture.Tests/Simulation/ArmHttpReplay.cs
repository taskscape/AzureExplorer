using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AzureArchitecture.Collector;

namespace AzureArchitecture.Tests.Simulation;

// Serves the Azure CLI fixtures as Azure Resource Manager HTTP responses, so the REST transport can be checked
// against the same simulated estate as the Azure CLI replay. Each request is translated back to the equivalent
// Azure CLI arguments and answered by the replay.
internal sealed class ArmHttpReplay(AzureCliReplay replay) : HttpMessageHandler
{
    public const string Manager = "https://management.azure.com/";
    private const string Tenant = "77777777-7777-4777-8777-777777777777";

    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentQueue<string> CliRequests { get; } = new();
    // Status codes returned, in order, before the first real answer, to exercise retries.
    public ConcurrentQueue<HttpStatusCode> Failures { get; } = new();
    public TimeSpan? RetryAfter { get; init; }
    // The body and extra headers of each simulated failure.
    public string? FailureBody { get; init; }
    public Dictionary<string, string> FailureHeaders { get; init; } = [];
    // When each Resource Manager request arrived, and the correlation ID it carried.
    public ConcurrentQueue<(DateTimeOffset At, string Request, string? Correlation)> Timeline { get; } = new();

    public AzureRestTransport CreateTransport() => new(this, ReadCliAsync) { MaxRetryDelay = TimeSpan.FromMilliseconds(20) };

    public Task<JsonElement> ReadCliAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        CliRequests.Enqueue(string.Join(' ', arguments));
        return arguments switch
        {
            ["account", "list", ..] => replay.ReadAsync(cancellationToken, arguments),
            ["cloud", "show"] => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                name = "AzureCloud",
                endpoints = new
                {
                    resourceManager = Manager, activeDirectoryResourceId = "https://management.core.windows.net/",
                    logAnalyticsResourceId = AzureCliReplay.LogAnalytics
                }
            })),
            ["account", "get-access-token", "--resource", "https://management.core.windows.net/", "--tenant", Tenant] =>
                Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    accessToken = "arm-fixture-token", expires_on = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
                })),
            ["account", "get-access-token", "--resource", AzureCliReplay.LogAnalytics, "--tenant", Tenant] =>
                Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    accessToken = "logs-fixture-token", expires_on = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
                })),
            _ => throw new InvalidDataException($"No replay for Azure CLI arguments: {string.Join(' ', arguments)}")
        };
    }

    // Azure CLI chooses API versions for single reads itself. Over HTTP the provider metadata must list every
    // type, so the simulated namespaces also advertise the types found in the inventory.
    private JsonElement WithInventoryTypes(string space, JsonElement metadata)
    {
        var listed = metadata.TryGetProperty("resourceTypes", out var types) ? types.EnumerateArray().ToList() : [];
        var names = listed.Select(type => type.GetProperty("resourceType").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        listed.AddRange(replay.ResourceTypes.Where(type => type.StartsWith(space + "/", StringComparison.OrdinalIgnoreCase))
            .Select(type => type[(space.Length + 1)..]).Where(names.Add)
            .Select(type => JsonSerializer.SerializeToElement(new { resourceType = type, apiVersions = new[] { "2023-01-01" } })));
        return JsonSerializer.SerializeToElement(new { @namespace = space, resourceTypes = listed });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.PathAndQuery}");
        // Log queries go to Log Analytics with a token for Log Analytics alone.
        if (uri.GetLeftPart(UriPartial.Authority) == AzureCliReplay.LogAnalytics)
        {
            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: "logs-fixture-token" } || request.Method != HttpMethod.Post)
                throw new InvalidOperationException("Unexpected Log Analytics request.");
            var logQuery = await request.Content!.ReadAsStringAsync(cancellationToken);
            var subscriptionId = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[2];
            try
            {
                var answer = await replay.ReadAsync(cancellationToken,
                    "rest", "--method", "post", "--url", uri.AbsoluteUri, "--resource", AzureCliReplay.LogAnalytics, "--body", logQuery,
                    "--subscription", subscriptionId);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.GetRawText(), Encoding.UTF8, "application/json") };
            }
            catch (InvalidOperationException)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"InsufficientAccessError"}}""") };
            }
        }
        if (uri.GetLeftPart(UriPartial.Authority) + "/" != Manager ||
            request.Headers.Authorization is not { Scheme: "Bearer", Parameter: "arm-fixture-token" })
            throw new InvalidOperationException("Unexpected Azure Resource Manager request.");
        Timeline.Enqueue((DateTimeOffset.UtcNow, $"{request.Method} {uri.AbsolutePath}",
            request.Headers.TryGetValues("x-ms-correlation-request-id", out var ids) ? ids.Single() : null));
        if (Failures.TryDequeue(out var failure))
        {
            var failed = new HttpResponseMessage(failure)
            {
                Headers = { RetryAfter = RetryAfter is { } delay ? new(delay) : null },
                Content = new StringContent(FailureBody ?? "", Encoding.UTF8, "application/json")
            };
            foreach (var (name, value) in FailureHeaders)
                failed.Headers.TryAddWithoutValidation(name, value);
            return failed;
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var subscription = path.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["subscriptions", var id, ..] ? id
            : "11111111-1111-4111-8111-111111111111";
        string[] arguments;
        if (request.Method == HttpMethod.Post)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var url = path.Equals("/providers/Microsoft.ResourceGraph/resources", StringComparison.Ordinal)
                ? AzureCollector.ResourceGraphPath : uri.PathAndQuery;
            arguments = ["rest", "--method", "post", "--url", url, "--body", body];
        }
        else if (path.EndsWith("/resourcegroups", StringComparison.OrdinalIgnoreCase) && path.Count(c => c == '/') == 3)
            arguments = ["group", "list"];
        else if (path.EndsWith("/resources", StringComparison.OrdinalIgnoreCase) && path.Count(c => c == '/') == 3)
            arguments = ["resource", "list"];
        else if (path.Split('/') is ["", "subscriptions", _, "providers", var provider])
            arguments = ["provider", "show", "--namespace", provider];
        else if (replay.IsResource(path))
        {
            if (query["api-version"] is not { Length: > 0 })
                throw new InvalidDataException("A resource read must carry an API version.");
            arguments = ["resource", "show", "--ids", path];
        }
        else
            arguments = ["rest", "--method", "get", "--url", uri.PathAndQuery];

        JsonElement result;
        try
        {
            result = await replay.ReadAsync(cancellationToken, [.. arguments, "--subscription", subscription]);
        }
        catch (KeyNotFoundException) when (arguments is ["provider", "show", "--namespace", var missing])
        {
            result = JsonSerializer.SerializeToElement(new { @namespace = missing, resourceTypes = Array.Empty<object>() });
        }
        catch (InvalidOperationException)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"code":"NotFound"}}""") };
        }

        if (arguments is ["group", "list"] or ["resource", "list"])
            result = JsonSerializer.SerializeToElement(new { value = result });
        if (arguments is ["provider", "show", "--namespace", var space])
            result = WithInventoryTypes(space, result);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(result.GetRawText(), Encoding.UTF8, "application/json")
        };
    }
}
