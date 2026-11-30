using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AzureArchitecture.Topology;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AzureArchitecture.Collector;

// Answers the collector's requests over HTTPS against Azure Resource Manager instead of starting an Azure CLI
// process for each one. Azure CLI is still used, once per capture or token lifetime, to list the signed-in
// accounts, read the configured cloud's endpoints and obtain an access token for each tenant. Requests are
// only ever sent to the cloud's Resource Manager host, so a continuation link cannot redirect a token elsewhere,
// except log queries, which go to the cloud's Log Analytics host with a token for that host alone.
public sealed class AzureRestTransport : IDisposable
{
    private const string ArmVersion = "2021-04-01";
    private const int Attempts = 4;
    private const string ResourceManager = "Azure Resource Manager";
    private const string ResourceGraph = "Azure Resource Graph";
    private const string LogAnalytics = "Log Analytics";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly HttpClient client;
    private readonly ReadAzureCli cli;
    private readonly ILogger logger;
    private readonly SemaphoreSlim tokenGate = new(1);
    private readonly SemaphoreSlim cloudGate = new(1);
    private readonly ConcurrentDictionary<string, string> tenants = new(Ids);
    private readonly ConcurrentDictionary<string, Lazy<Task<Dictionary<string, string>>>> versions = new(Ids);
    private readonly Dictionary<string, (string Token, DateTimeOffset Expires)> tokens = new(Ids);
    // The UTC ticks until which each service is paused after throttling.
    private readonly ConcurrentDictionary<string, long> pauses = new(StringComparer.Ordinal);
    private CloudEndpoints? cloud;

    private sealed record CloudEndpoints(Uri ResourceManager, string Audience, string? LogAnalytics, JsonElement Reported);

    public AzureRestTransport(HttpMessageHandler? handler = null, ReadAzureCli? cli = null, ILogger? logger = null)
    {
        this.logger = logger ?? NullLogger.Instance;
        // Connections are renewed every few minutes, so a long-running watch or web host follows DNS changes.
        client = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(100);
        var azureCli = new Lazy<AzureCli>(() => new AzureCli(this.logger));
        this.cli = cli ?? ((token, arguments) => azureCli.Value.ReadAsync(token, arguments));
    }

    // Caps the fallback backoff when Azure does not specify Retry-After.
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    // The longest wait Azure may ask for before a retry. A longer one fails the request instead of stalling the capture.
    public TimeSpan MaxServerDelay { get; init; } = TimeSpan.FromMinutes(2);

    public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        if (arguments is ["account", "list", ..])
        {
            var accounts = await cli(cancellationToken, arguments);
            if (accounts.ValueKind == JsonValueKind.Array)
            {
                foreach (var account in accounts.EnumerateArray())
                {
                    if (Text(account, "id") is { Length: > 0 } id && Text(account, "tenantId") is { Length: > 0 } tenant)
                        tenants[id] = tenant;
                }
            }
            return accounts;
        }
        if (arguments is ["cloud", "show"])
            return (await CloudAsync(cancellationToken)).Reported;

        if (arguments is not [.., "--subscription", var subscription] || !Guid.TryParse(subscription, out _))
            throw new InvalidOperationException("Azure requests must be pinned to a subscription.");
        var scope = "/subscriptions/" + Uri.EscapeDataString(subscription);
        return arguments[..^2] switch
        {
            ["rest", "--method", var method, "--url", var url] => await SendAsync(method, url, null, subscription, cancellationToken),
            ["rest", "--method", var method, "--url", var url, "--body", var body] => await SendAsync(method, url, body, subscription, cancellationToken),
            ["rest", "--method", var method, "--url", var url, "--resource", var resource, "--body", var body] =>
                await SendAsync(method, url, body, subscription, cancellationToken, resource),
            ["group", "list"] => await ListAsync($"{scope}/resourcegroups?api-version={ArmVersion}", subscription, cancellationToken),
            ["resource", "list"] => await ListAsync($"{scope}/resources?api-version={ArmVersion}", subscription, cancellationToken),
            ["provider", "show", "--namespace", var provider] =>
                await SendAsync("get", $"{scope}/providers/{Uri.EscapeDataString(provider)}?api-version={ArmVersion}", null, subscription,
                    cancellationToken),
            ["resource", "show", "--ids", var id] => await ShowAsync(id, subscription, cancellationToken),
            var other => throw new InvalidOperationException($"Unsupported Azure request: {string.Join(' ', other.Take(2))}.")
        };
    }

    public void Dispose()
    {
        client.Dispose();
        tokenGate.Dispose();
        cloudGate.Dispose();
    }

    // Reads one resource with the newest stable API version its provider advertises.
    private async Task<JsonElement> ShowAsync(string id, string subscription, CancellationToken cancellationToken)
    {
        if (!ArmId.TryParse(id, out var resource))
            throw new InvalidOperationException("Unsupported Azure resource ID.");
        var provider = resource.Type.Split('/')[0];
        var lookup = versions.GetOrAdd(provider, key => new Lazy<Task<Dictionary<string, string>>>(
            () => ReadVersionsAsync(key, subscription, cancellationToken)));
        Dictionary<string, string> available;
        try
        {
            available = await lookup.Value;
        }
        catch
        {
            versions.TryRemove(new KeyValuePair<string, Lazy<Task<Dictionary<string, string>>>>(provider, lookup));
            throw;
        }
        if (!AzureCollector.TryFindApiVersion(available, resource.Type[(provider.Length + 1)..], out var version))
            throw new InvalidOperationException($"No API version available for {resource.Type}.");
        var path = string.Join('/', resource.Id.Split('/').Select(Uri.EscapeDataString));
        return await SendAsync("get", $"{path}?api-version={Uri.EscapeDataString(version)}", null, subscription, cancellationToken);
    }

    private async Task<Dictionary<string, string>> ReadVersionsAsync(string provider, string subscription, CancellationToken cancellationToken)
    {
        var metadata = await SendAsync("get",
            $"/subscriptions/{Uri.EscapeDataString(subscription)}/providers/{Uri.EscapeDataString(provider)}?api-version={ArmVersion}",
            null, subscription, cancellationToken);
        var result = new Dictionary<string, string>(Ids);
        if (Value(metadata, "resourceTypes") is not { ValueKind: JsonValueKind.Array } types)
            return result;
        foreach (var type in types.EnumerateArray())
        {
            var all = Value(type, "apiVersions") is { ValueKind: JsonValueKind.Array } list
                ? list.EnumerateArray().Select(item => item.GetString() ?? "").Where(item => item.Length > 0)
                    .OrderDescending(StringComparer.Ordinal).ToArray()
                : [];
            if ((all.FirstOrDefault(item => item.Length == 10) ?? all.FirstOrDefault()) is { } version && Text(type, "resourceType") is { } name)
                result[name] = version;
        }
        return result;
    }

    // Lists a paged ARM collection and returns its items as one array, as Azure CLI does.
    private async Task<JsonElement> ListAsync(string path, string subscription, CancellationToken cancellationToken)
    {
        var items = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = path;
        while (next is not null)
        {
            if (!seen.Add(next))
                throw new InvalidOperationException("Repeated ARM continuation URL.");
            var page = await SendAsync("get", next, null, subscription, cancellationToken);
            if (Value(page, "value") is not { ValueKind: JsonValueKind.Array } values)
                throw new InvalidOperationException("Unexpected ARM collection response.");
            items.AddRange(values.EnumerateArray());
            next = Text(page, "nextLink") is { Length: > 0 } link ? link : null;
        }
        return JsonSerializer.SerializeToElement(items);
    }

    // Sends a request to Resource Manager, or with a resource, to the cloud's Log Analytics API. Any other host,
    // or a resource the cloud doesn't report, is refused before a token is requested.
    // Transient failures are retried with exponential backoff and jitter, waiting at least as long as Azure asks.
    // Throttling pauses every request to the same service, so parallel readers don't each run into the limit.
    private async Task<JsonElement> SendAsync(string method, string url, string? body, string subscription, CancellationToken cancellationToken,
        string? resource = null)
    {
        var endpoints = await CloudAsync(cancellationToken);
        var (host, audience, service) = (endpoints.ResourceManager, endpoints.Audience, ResourceManager);
        if (resource is not null)
        {
            if (endpoints.LogAnalytics is not { } logs || !logs.Equals(resource.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refused a request for an unknown Azure resource.");
            (host, audience, service) = (new Uri(logs + "/"), logs, LogAnalytics);
        }
        var target = Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "https" or "http"
            ? absolute : new Uri(host, url);
        if (target.Scheme != Uri.UriSchemeHttps || !target.Host.Equals(host.Host, StringComparison.OrdinalIgnoreCase) ||
            target.Port != host.Port)
            throw new InvalidOperationException($"Refused a request outside {service}.");
        // Resource Graph has its own per-user quota, separate from Resource Manager's.
        if (service == ResourceManager && target.AbsolutePath.StartsWith("/providers/Microsoft.ResourceGraph/", StringComparison.OrdinalIgnoreCase))
            service = ResourceGraph;
        var describe = $"{method.ToUpperInvariant()} {target.AbsolutePath}";
        var capture = AzureCapture.Current;

        var refreshed = false;
        for (var attempt = 1; ; attempt++)
        {
            await WaitForPauseAsync(service, cancellationToken);
            using var request = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), target);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(subscription, audience, cancellationToken));
            if (capture is not null)
                request.Headers.TryAddWithoutValidation("x-ms-correlation-request-id", capture.CorrelationId);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            capture?.CountRequest();
            var started = Stopwatch.GetTimestamp();
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            }
            catch (Exception error) when (error is HttpRequestException ||
                error is TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                var reason = error is TaskCanceledException ? $"no answer within {client.Timeout.TotalSeconds:0} s" : "could not connect";
                if (attempt < Attempts)
                {
                    var delay = Backoff(attempt);
                    capture?.CountRetry();
                    AzureLog.RequestRetrying(logger, service, describe, reason, (long)delay.TotalMilliseconds, "backoff", attempt, Attempts, null);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }
                throw Failed(new AzureRequestException($"{service} could not be reached for {describe}.", service, null, null, null,
                    capture?.CorrelationId, attempt, transient: true, error), describe, reason);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                var requestId = Header(response, "x-ms-request-id") ?? Header(response, "request-id");
                AzureLog.RequestCompleted(logger, service, describe, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, attempt,
                    requestId);
                if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
                {
                    // The cached token may have been revoked or expired early. Request a new one once.
                    refreshed = true;
                    AzureLog.TokenRejected(logger, service, describe);
                    await ForgetTokenAsync(subscription, audience, cancellationToken);
                    attempt--;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    var code = AzureRequestException.ReadErrorCode(await ReadErrorBodyAsync(response, cancellationToken));
                    var reason = $"HTTP {status}" + (code is null ? "" : $" ({code})");
                    var transient = AzureRequestException.IsTransientStatus(status);
                    if (status == 429)
                        capture?.CountThrottled();
                    if (transient && attempt < Attempts)
                    {
                        var (delay, source) = RetryDelay(response, attempt);
                        if (delay <= MaxServerDelay)
                        {
                            if (status == 429)
                                Pause(service, delay);
                            capture?.CountRetry();
                            AzureLog.RequestRetrying(logger, service, describe, reason, (long)delay.TotalMilliseconds, source, attempt, Attempts,
                                requestId);
                            await Task.Delay(delay, cancellationToken);
                            continue;
                        }
                        // A capture that stalls for that long is worse than a notice, and retrying sooner than asked is refused.
                        AzureLog.RetryDelayTooLong(logger, service, describe, (long)delay.TotalMilliseconds, (long)MaxServerDelay.TotalMilliseconds);
                    }
                    throw Failed(new AzureRequestException($"{service} returned {reason} for {describe}.", service, status, code, requestId,
                        capture?.CorrelationId, attempt, transient), describe, reason);
                }

                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(text))
                    return JsonSerializer.SerializeToElement(new { });
                try
                {
                    using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 128 });
                    return document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    throw new InvalidOperationException($"{service} returned invalid JSON for {describe}.");
                }
            }
        }

        AzureRequestException Failed(AzureRequestException error, string operation, string reason)
        {
            capture?.CountFailure();
            AzureLog.RequestFailed(logger, error.Service, operation, reason, error.Attempts, error.Status, error.ErrorCode, error.RequestId,
                error.CorrelationId);
            return error;
        }
    }

    // Exponential backoff with jitter, so parallel readers that failed together don't retry together.
    private TimeSpan Backoff(int attempt)
    {
        var ceiling = Math.Min(MaxRetryDelay.TotalMilliseconds, 500 * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(ceiling / 2 + Random.Shared.NextDouble() * ceiling / 2);
    }

    // How long Azure asked to wait: Retry-After, the millisecond variants some services send, or for Resource Graph
    // the time until the user's quota resets. Without any of them, the backoff.
    private (TimeSpan Delay, string Source) RetryDelay(HttpResponseMessage response, int attempt)
    {
        TimeSpan? asked = response.Headers.RetryAfter?.Delta ??
            (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        var source = "Retry-After";
        if (asked is null && (Header(response, "retry-after-ms") ?? Header(response, "x-ms-retry-after-ms")) is { } milliseconds &&
            double.TryParse(milliseconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and < 1e9)
            (asked, source) = (TimeSpan.FromMilliseconds(value), "retry-after-ms");
        if (asked is null && response.StatusCode == HttpStatusCode.TooManyRequests &&
            Header(response, "x-ms-user-quota-resets-after") is { } resets &&
            TimeSpan.TryParse(resets, CultureInfo.InvariantCulture, out var reset))
            (asked, source) = (reset, "quota reset");
        if (asked is { } delay)
            return (delay < TimeSpan.Zero ? TimeSpan.Zero : delay, source);
        return (Backoff(attempt), "backoff");
    }

    private async Task WaitForPauseAsync(string service, CancellationToken cancellationToken)
    {
        if (pauses.TryGetValue(service, out var until) && until - DateTimeOffset.UtcNow.UtcTicks is > 0 and var remaining)
            await Task.Delay(TimeSpan.FromTicks(remaining), cancellationToken);
    }

    private void Pause(string service, TimeSpan delay)
    {
        var until = DateTimeOffset.UtcNow.Add(delay).UtcTicks;
        if (until <= pauses.GetValueOrDefault(service))
            return;
        pauses.AddOrUpdate(service, until, (_, known) => Math.Max(known, until));
        AzureLog.ThrottlePause(logger, service, (long)delay.TotalMilliseconds);
    }

    private static async Task<string?> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 and <= 200 } value ? value : null;

    private async Task<CloudEndpoints> CloudAsync(CancellationToken cancellationToken)
    {
        if (cloud is { } known)
            return known;
        await cloudGate.WaitAsync(cancellationToken);
        try
        {
            if (cloud is { } loaded)
                return loaded;
            var result = await cli(cancellationToken, "cloud", "show");
            var endpoints = Value(result, "endpoints");
            if (!Uri.TryCreate(Text(endpoints, "resourceManager"), UriKind.Absolute, out var manager) || manager.Scheme != Uri.UriSchemeHttps ||
                Text(endpoints, "activeDirectoryResourceId") is not { Length: > 0 } audience)
                throw new InvalidOperationException("Azure CLI did not report the cloud's Resource Manager endpoint.");
            // Log queries are allowed only to an https origin without a path, so a token can't be sent anywhere else.
            var logs = Uri.TryCreate(Text(endpoints, "logAnalyticsResourceId"), UriKind.Absolute, out var analytics) &&
                analytics.Scheme == Uri.UriSchemeHttps && analytics.AbsolutePath == "/" && analytics.Query.Length == 0
                ? analytics.GetLeftPart(UriPartial.Authority) : null;
            cloud = new CloudEndpoints(manager, audience, logs, result.Clone());
            return cloud;
        }
        finally
        {
            cloudGate.Release();
        }
    }

    // Tokens are kept per tenant and per audience, so a Log Analytics token is never sent to Resource Manager.
    private string TokenKey(string subscription, string audience) =>
        (tenants.TryGetValue(subscription, out var tenant) ? tenant : "subscription:" + subscription) + " " + audience;

    private async Task<string> TokenAsync(string subscription, string audience, CancellationToken cancellationToken)
    {
        var key = TokenKey(subscription, audience);
        await tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (tokens.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow.AddMinutes(5))
                return cached.Token;
            var capture = AzureCapture.Current;
            if (capture?.SignInFailure is { } earlier)
                throw earlier;
            JsonElement result;
            string? tenant;
            try
            {
                result = await cli(cancellationToken, "account", "get-access-token", "--resource", audience,
                    tenants.TryGetValue(subscription, out tenant) ? "--tenant" : "--subscription", tenant ?? subscription);
            }
            catch (AzureSignInException error) when (capture is not null)
            {
                capture.SignInFailure = error;
                throw;
            }
            if (Text(result, "accessToken") is not { Length: > 0 } token)
                throw new InvalidOperationException("Azure CLI returned no access token. Run az login.");
            var expires = Expiry(result);
            tokens[key] = (token, expires);
            AzureLog.TokenObtained(logger, audience, tenant ?? "of subscription " + subscription, expires);
            return token;
        }
        finally
        {
            tokenGate.Release();
        }
    }

    private async Task ForgetTokenAsync(string subscription, string audience, CancellationToken cancellationToken)
    {
        await tokenGate.WaitAsync(cancellationToken);
        try
        {
            tokens.Remove(TokenKey(subscription, audience));
        }
        finally
        {
            tokenGate.Release();
        }
    }

    private static DateTimeOffset Expiry(JsonElement result)
    {
        var expires = Value(result, "expires_on");
        long seconds = 0;
        if (expires.ValueKind == JsonValueKind.Number && expires.TryGetInt64(out seconds) ||
            expires.ValueKind == JsonValueKind.String && long.TryParse(expires.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        // Older Azure CLI versions report only a local time.
        return DateTime.TryParse(Text(result, "expiresOn"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local)
            ? new DateTimeOffset(local) : DateTimeOffset.UtcNow.AddMinutes(30);
    }

    private static JsonElement Value(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value : default;

    private static string? Text(JsonElement item, string property) =>
        Value(item, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
