using System.Globalization;
using System.Net;

namespace AzureArchitecture.Collector;

// When to try a failed HTTP request again: never sooner than the service asks, otherwise after an exponential backoff
// with jitter, so parallel callers that failed together don't retry together.
public static class RetryTiming
{
    public static bool IsTransient(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    // Half of the capped exponential delay, plus a random part of the other half.
    public static TimeSpan Backoff(int attempt, TimeSpan max)
    {
        var ceiling = Math.Min(max.TotalMilliseconds, 500 * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(ceiling / 2 + Random.Shared.NextDouble() * ceiling / 2);
    }

    // How long the service asked to wait: Retry-After, the millisecond variants Azure services send, or for a throttled
    // Resource Graph query the time until the user's quota resets. Null when it didn't say.
    public static (TimeSpan Delay, string Source)? Requested(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
            return (NotNegative(delta), "Retry-After");
        if (response.Headers.RetryAfter?.Date is { } date)
            return (NotNegative(date - DateTimeOffset.UtcNow), "Retry-After");
        if ((Header(response, "retry-after-ms") ?? Header(response, "x-ms-retry-after-ms")) is { } milliseconds &&
            double.TryParse(milliseconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is >= 0 and < 1e9)
            return (TimeSpan.FromMilliseconds(value), "retry-after-ms");
        if (response.StatusCode == HttpStatusCode.TooManyRequests && Header(response, "x-ms-user-quota-resets-after") is { } resets &&
            TimeSpan.TryParse(resets, CultureInfo.InvariantCulture, out var reset))
            return (NotNegative(reset), "quota reset");
        return null;
    }

    public static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 and <= 200 } value ? value : null;

    private static TimeSpan NotNegative(TimeSpan delay) => delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
}
