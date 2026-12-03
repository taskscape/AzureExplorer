using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzureArchitecture.Collector;

// A request to Azure that failed, with what Azure said about it. It is an InvalidOperationException, so callers that
// report a failed read still catch it. Only the status, Azure's error code and request IDs are kept: Azure's error
// messages can name the signed-in account or its object ID, so they are never copied.
public sealed partial class AzureRequestException(
    string message, string service, int? status, string? errorCode, string? requestId, string? correlationId, int attempts,
    bool transient, Exception? inner = null) : InvalidOperationException(message, inner)
{
    // Azure Resource Manager, Azure Resource Graph, Log Analytics or Azure CLI.
    public string Service { get; } = service;

    // The HTTP status, or null when Azure couldn't be reached or the request went through Azure CLI.
    public int? Status { get; } = status;

    // Azure's error code, such as AuthorizationFailed, ResourceNotFound or RateLimiting.
    public string? ErrorCode { get; } = errorCode;

    // x-ms-request-id, which Azure support asks for.
    public string? RequestId { get; } = requestId;

    // x-ms-correlation-request-id, shared by every request of one capture.
    public string? CorrelationId { get; } = correlationId;

    public int Attempts { get; } = attempts;

    // Throttling, a timeout, a server error or no connection: the same request may succeed later.
    public bool Transient { get; } = transient;

    // When Azure asked for a longer wait than one request may stall for, the time it said the request may be tried again.
    public DateTimeOffset? RetryAt { get; init; }

    // A sentence for a capture notice, such as "Azure answered HTTP 403 (AuthorizationFailed)." It names no resource,
    // because the notice it is added to already does.
    public string Explanation => Status switch
    {
        null when Service == "Azure CLI" => ErrorCode is { } cliCode ? $"Azure CLI reported {cliCode}." : "Azure CLI reported an error.",
        null => $"{Service} could not be reached{Tries}.",
        429 => $"{Service} throttled the request{Code}{Tries}.",
        _ => $"{Service} answered HTTP {Status}{Code}{Tries}."
    };

    private string Code => ErrorCode is { } code ? $" ({code})" : "";
    private string Tries => Attempts > 1 ? $" after {Attempts} attempts" : "";

    public static bool IsTransientStatus(int status) => RetryTiming.IsTransient(status);

    // Reads error.code from an Azure error response, such as {"error":{"code":"AuthorizationFailed","message":"..."}}.
    public static string? ReadErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length > 1_000_000)
            return null;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
                root = error;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String ? SafeCode(code.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Reads the error code from Azure CLI's error output, such as "ERROR: (AuthorizationFailed) The client ...".
    public static string? ReadCliErrorCode(string? errors) =>
        string.IsNullOrWhiteSpace(errors) ? null
        : CliCode().Match(errors) is { Success: true } found ? SafeCode(found.Groups[1].Value) : null;

    // An error code is an identifier. Anything else is dropped rather than shown.
    public static string? SafeCode(string? value) => value is { Length: > 0 and <= 80 } && SafeText().IsMatch(value) ? value : null;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.\-]*$")]
    private static partial Regex SafeText();

    [GeneratedRegex(@"(?:ERROR: \(|^\(|Code: )([A-Za-z][A-Za-z0-9_.\-]{1,79})\)?", RegexOptions.Multiline)]
    private static partial Regex CliCode();
}
