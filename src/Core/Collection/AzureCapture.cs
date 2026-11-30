namespace AzureArchitecture.Collector;

// One capture in progress. Its correlation ID is sent as x-ms-correlation-request-id on every Resource Manager request,
// so Azure's own logs can group a capture's calls, and it is written on every log line of the capture. The counts
// describe how hard the capture had to work. It flows with the async context, so a transport shared by several
// captures attributes each request to the capture that made it.
public sealed class AzureCapture
{
    private static readonly AsyncLocal<AzureCapture?> current = new();
    private int requests;
    private int retries;
    private int throttled;
    private int failed;

    public string CorrelationId { get; } = Guid.NewGuid().ToString("D");

    public static AzureCapture? Current => current.Value;

    public int Requests => Volatile.Read(ref requests);
    public int Retries => Volatile.Read(ref retries);
    public int Throttled => Volatile.Read(ref throttled);
    public int Failed => Volatile.Read(ref failed);

    // Makes this capture current for the calling async flow until the result is disposed.
    public IDisposable Begin()
    {
        var previous = current.Value;
        current.Value = this;
        return new Restore(previous);
    }

    internal void CountRequest() => Interlocked.Increment(ref requests);
    internal void CountRetry() => Interlocked.Increment(ref retries);
    internal void CountThrottled() => Interlocked.Increment(ref throttled);
    internal void CountFailure() => Interlocked.Increment(ref failed);

    // The first sign-in failure of this capture. Later token requests fail with it instead of asking Azure CLI again.
    // It is kept per capture, so a capture started after az login tries again.
    internal AzureSignInException? SignInFailure { get; set; }

    private sealed class Restore(AzureCapture? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}

// A capture ran past CollectorOptions.Timeout. Its reads were cancelled and nothing was published.
public sealed class AzureCaptureTimeoutException(TimeSpan limit)
    : InvalidOperationException($"The Azure capture did not finish within {limit.TotalMinutes:0.#} minute(s). Try again later, or capture fewer subscriptions.");
