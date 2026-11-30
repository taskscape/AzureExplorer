using Microsoft.Extensions.Logging;

namespace AzureArchitecture.Collector;

// Log events of Azure collection. Paths name Azure resources but never carry tokens, request or response bodies,
// Azure's error messages, Azure CLI output or IP addresses.
internal static partial class AzureLog
{
    // Requests over HTTPS (1000–1099).
    [LoggerMessage(1001, LogLevel.Debug, "{Service} {Operation} answered HTTP {Status} in {ElapsedMs} ms (attempt {Attempt}, request {RequestId}).")]
    public static partial void RequestCompleted(ILogger logger, string service, string operation, int status, long elapsedMs, int attempt,
        string? requestId);

    [LoggerMessage(1002, LogLevel.Warning,
        "{Service} {Operation}: {Reason}. Retrying in {DelayMs} ms ({DelaySource}), attempt {Attempt} of {Attempts} (request {RequestId}).")]
    public static partial void RequestRetrying(ILogger logger, string service, string operation, string reason, long delayMs,
        string delaySource, int attempt, int attempts, string? requestId);

    [LoggerMessage(1003, LogLevel.Debug,
        "{Service} {Operation} failed: {Reason} after {Attempts} attempt(s) (status {Status}, error {ErrorCode}, request {RequestId}, correlation {CorrelationId}).")]
    public static partial void RequestFailed(ILogger logger, string service, string operation, string reason, int attempts, int? status,
        string? errorCode, string? requestId, string? correlationId);

    [LoggerMessage(1004, LogLevel.Warning, "{Service} rejected the cached token for {Operation}. Requesting a new one.")]
    public static partial void TokenRejected(ILogger logger, string service, string operation);

    [LoggerMessage(1005, LogLevel.Debug, "Obtained a token for {Audience} in tenant {Tenant}, valid until {Expires:u}.")]
    public static partial void TokenObtained(ILogger logger, string audience, string tenant, DateTimeOffset expires);

    [LoggerMessage(1006, LogLevel.Warning,
        "{Service} asked to wait {DelayMs} ms, longer than the {LimitMs} ms limit. {Operation} is not retried.")]
    public static partial void RetryDelayTooLong(ILogger logger, string service, string operation, long delayMs, long limitMs);

    [LoggerMessage(1007, LogLevel.Information, "Pausing {Service} requests for {DelayMs} ms after throttling.")]
    public static partial void ThrottlePause(ILogger logger, string service, long delayMs);

    // Azure CLI (1100–1199).
    [LoggerMessage(1101, LogLevel.Debug, "Azure CLI {Command} finished in {ElapsedMs} ms.")]
    public static partial void CliCompleted(ILogger logger, string command, long elapsedMs);

    [LoggerMessage(1102, LogLevel.Warning, "Azure CLI {Command} exited with code {ExitCode} after {ElapsedMs} ms (error {ErrorCode}).")]
    public static partial void CliFailed(ILogger logger, string command, int exitCode, long elapsedMs, string? errorCode);

    [LoggerMessage(1103, LogLevel.Warning, "Azure CLI {Command} did not finish within {TimeoutSeconds} s and was stopped.")]
    public static partial void CliTimedOut(ILogger logger, string command, int timeoutSeconds);

    [LoggerMessage(1104, LogLevel.Warning, "Azure CLI {Command} failed: {Reason}")]
    public static partial void CliSignIn(ILogger logger, string command, string reason);

    // Captures (1200–1299).
    [LoggerMessage(1201, LogLevel.Information, "Capture {CorrelationId} started for {Subscriptions} subscription(s).")]
    public static partial void CaptureStarted(ILogger logger, string correlationId, int subscriptions);

    [LoggerMessage(1202, LogLevel.Information,
        "Capture gap: {Notice} Cause: {Cause} (request {RequestId}, correlation {CorrelationId}, transient {Transient}).")]
    public static partial void CaptureGap(ILogger logger, string notice, string cause, string? requestId, string? correlationId, bool transient);

    [LoggerMessage(1206, LogLevel.Information, "Capture gap: {Notice} Cause: {Cause}")]
    public static partial void CaptureGapWithCause(ILogger logger, string notice, string cause);

    [LoggerMessage(1207, LogLevel.Information, "Capture gap: {Notice}")]
    public static partial void CaptureGapWithoutCause(ILogger logger, string notice);

    [LoggerMessage(1203, LogLevel.Information,
        "Capture {CorrelationId} finished in {ElapsedMs} ms: {Resources} resources, {Links} links, {Notices} notice(s); " +
        "{Requests} request(s), {Retries} retry(ies), {Throttled} throttled, {Failed} failed.")]
    public static partial void CaptureCompleted(ILogger logger, string correlationId, long elapsedMs, int resources, int links, int notices,
        int requests, int retries, int throttled, int failed);

    [LoggerMessage(1204, LogLevel.Warning,
        "Capture {CorrelationId} failed after {ElapsedMs} ms: {Reason} ({Requests} request(s), {Retries} retry(ies), {Throttled} throttled, {Failed} failed).")]
    public static partial void CaptureFailed(ILogger logger, string correlationId, long elapsedMs, string reason, int requests, int retries,
        int throttled, int failed);

    [LoggerMessage(1208, LogLevel.Information, "Trying {Count} read(s) again that failed because of throttling, a timeout or an outage, after {PauseMs} ms.")]
    public static partial void RetryingReads(ILogger logger, int count, long pauseMs);

    [LoggerMessage(1209, LogLevel.Information, "Read on the second try: {Notice}")]
    public static partial void ReadRecovered(ILogger logger, string notice);

    [LoggerMessage(1205, LogLevel.Warning,
        "Azure Resource Graph is throttled or unavailable ({Reason}). The inventory is not read one resource at a time, which would add load.")]
    public static partial void NoFallbackWhileThrottled(ILogger logger, string reason);
}
