using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using Microsoft.Extensions.Logging;

namespace AzureArchitecture.Tests;

public sealed class RetryAndLoggingTests
{
    private const string Subscription = "11111111-1111-4111-8111-111111111111";
    private static readonly string[] GroupList = ["group", "list", "--subscription", Subscription];

    private static async Task<AzureRestTransport> SignedInAsync(ArmHttpReplay http, TimeSpan? maxServerDelay = null, ILogger? logger = null)
    {
        var transport = new AzureRestTransport(http, http.ReadCliAsync, logger)
        {
            MaxRetryDelay = TimeSpan.FromMilliseconds(20), MaxServerDelay = maxServerDelay ?? TimeSpan.FromMinutes(2)
        };
        await transport.ReadAsync(CancellationToken.None, "account", "list");
        return transport;
    }

    [Fact]
    public async Task Keeps_azures_error_code_and_request_id_but_not_its_message()
    {
        var http = new ArmHttpReplay(new AzureCliReplay())
        {
            FailureBody = """{"error":{"code":"AuthorizationFailed","message":"The client 'ops@example.test' with object id '0f0f' does not have authorization."}}""",
            FailureHeaders = { ["x-ms-request-id"] = "req-123" }
        };
        http.Failures.Enqueue(HttpStatusCode.Forbidden);
        var log = new ListLogger();
        using var transport = await SignedInAsync(http, logger: log);

        var error = await Assert.ThrowsAsync<AzureRequestException>(() => transport.ReadAsync(CancellationToken.None, GroupList));

        Assert.Equal((403, "AuthorizationFailed", "req-123", false), (error.Status, error.ErrorCode, error.RequestId, error.Transient));
        Assert.Equal("Azure Resource Manager answered HTTP 403 (AuthorizationFailed).", error.Explanation);
        Assert.DoesNotContain("ops@example.test", error.Message);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("req-123", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("ops@example.test", StringComparison.Ordinal) ||
            entry.Message.Contains("arm-fixture-token", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Retries_timeouts_throttling_and_server_errors(HttpStatusCode status)
    {
        var http = new ArmHttpReplay(new AzureCliReplay());
        http.Failures.Enqueue(status);
        var log = new ListLogger();
        using var transport = await SignedInAsync(http, logger: log);

        var groups = await transport.ReadAsync(CancellationToken.None, GroupList);

        Assert.Equal(7, groups.GetArrayLength());
        Assert.Equal(2, http.Requests.Count);
        Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains($"HTTP {(int)status}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fails_at_once_when_azure_asks_to_wait_longer_than_the_limit()
    {
        var http = new ArmHttpReplay(new AzureCliReplay()) { RetryAfter = TimeSpan.FromSeconds(30) };
        http.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var transport = await SignedInAsync(http, maxServerDelay: TimeSpan.FromMilliseconds(100));
        var watch = Stopwatch.StartNew();
        var sent = DateTimeOffset.UtcNow;

        var error = await Assert.ThrowsAsync<AzureRequestException>(() => transport.ReadAsync(CancellationToken.None, GroupList));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal((429, true, 1), (error.Status, error.Transient, error.Attempts));
        Assert.Single(http.Requests);
        // The caller is told when Azure will take the request again.
        Assert.InRange(error.RetryAt!.Value - sent, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(36));
    }

    [Fact]
    public async Task Says_when_azure_takes_a_request_again_after_the_last_attempt_was_throttled()
    {
        var http = new ArmHttpReplay(new AzureCliReplay()) { RetryAfter = TimeSpan.FromMilliseconds(50) };
        for (var attempt = 0; attempt < 4; attempt++)
            http.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var transport = await SignedInAsync(http);

        var error = await Assert.ThrowsAsync<AzureRequestException>(() => transport.ReadAsync(CancellationToken.None, GroupList));

        Assert.Equal((429, 4), (error.Status, error.Attempts));
        Assert.NotNull(error.RetryAt);
    }

    [Fact]
    public async Task Waits_for_the_resource_graph_quota_to_reset_when_there_is_no_retry_after()
    {
        var http = new ArmHttpReplay(new AzureCliReplay()) { FailureHeaders = { ["x-ms-user-quota-resets-after"] = "00:00:00.300" } };
        http.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var transport = await SignedInAsync(http);

        await transport.ReadAsync(CancellationToken.None, GroupList);

        var arrivals = http.Timeline.Select(entry => entry.At).ToArray();
        Assert.Equal(2, arrivals.Length);
        // The fallback backoff is at most 20 ms here, so only the quota header explains the wait.
        Assert.True(arrivals[1] - arrivals[0] >= TimeSpan.FromMilliseconds(250), $"Retried after {(arrivals[1] - arrivals[0]).TotalMilliseconds} ms.");
    }

    [Fact]
    public async Task Throttling_pauses_other_requests_to_the_same_service()
    {
        var http = new ArmHttpReplay(new AzureCliReplay()) { RetryAfter = TimeSpan.FromMilliseconds(400) };
        http.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var transport = await SignedInAsync(http);

        var first = transport.ReadAsync(CancellationToken.None, GroupList);
        await Task.Delay(100);
        var second = transport.ReadAsync(CancellationToken.None, "resource", "list", "--subscription", Subscription);
        await Task.WhenAll(first, second);

        var timeline = http.Timeline.ToArray();
        Assert.Equal(3, timeline.Length);
        // Without the pause the second request would arrive about 100 ms after the throttled one.
        Assert.All(timeline[1..], entry => Assert.True(entry.At - timeline[0].At >= TimeSpan.FromMilliseconds(350),
            $"{entry.Request} arrived {(entry.At - timeline[0].At).TotalMilliseconds} ms after the throttled request."));
    }

    [Fact]
    public async Task Sends_one_correlation_id_per_capture_and_logs_what_each_capture_took()
    {
        var http = new ArmHttpReplay(new AzureCliReplay());
        http.Failures.Enqueue(HttpStatusCode.ServiceUnavailable);
        var log = new ListLogger();
        using var transport = await SignedInAsync(http, logger: log);
        var collector = new AzureCollector(transport.ReadAsync, 6, logger: log);

        await collector.CollectAsync(CancellationToken.None);
        var first = http.Timeline.Select(entry => entry.Correlation).Distinct().ToArray();
        http.Timeline.Clear();
        await collector.CollectAsync(CancellationToken.None);
        var second = http.Timeline.Select(entry => entry.Correlation).Distinct().ToArray();

        Assert.True(Guid.TryParse(Assert.Single(first), out _));
        Assert.NotEqual(Assert.Single(first), Assert.Single(second));
        var summary = Assert.Single(log.Entries, entry => entry.Id == 1203 && entry.Message.Contains(first[0]!, StringComparison.Ordinal));
        Assert.Contains("1 retry(ies)", summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Does_not_read_every_resource_on_its_own_while_resource_graph_is_throttled()
    {
        var replay = new AzureCliReplay();
        ReadAzureCli throttled = (token, arguments) => arguments.Contains(AzureCollector.ResourceGraphPath)
            ? throw Throttled()
            : replay.ReadAsync(token, arguments);

        var error = await Assert.ThrowsAsync<AzureRequestException>(() =>
            new AzureCollector(throttled, 6).CollectAsync(CancellationToken.None));

        Assert.True(error.Transient);
        Assert.DoesNotContain(replay.Requests, request => request.StartsWith("resource ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gives_azures_reason_instead_of_a_permission_hint_when_a_read_was_throttled()
    {
        var replay = new AzureCliReplay { Options = new() { Costs = true } };
        ReadAzureCli costs = (token, arguments) => arguments.Any(argument => argument.Contains("Microsoft.CostManagement", StringComparison.Ordinal))
            ? throw Throttled()
            : replay.ReadAsync(token, arguments);

        var snapshot = await new AzureCollector(costs, 6, replay.Options).CollectAsync(CancellationToken.None);

        Assert.Contains("Cost data unavailable. Azure Resource Manager throttled the request (RateLimiting) after 4 attempts.", snapshot.Notices);
        Assert.DoesNotContain(snapshot.Notices, notice => notice.Contains("Cost Management Reader", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stops_a_capture_that_runs_past_its_time_limit()
    {
        var replay = new AzureCliReplay();
        ReadAzureCli stalled = async (token, arguments) =>
        {
            if (arguments.Contains(AzureCollector.ResourceGraphPath))
                await Task.Delay(Timeout.Infinite, token);
            return await replay.ReadAsync(token, arguments);
        };
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<AzureCaptureTimeoutException>(() =>
            new AzureCollector(stalled, 6, new() { Timeout = TimeSpan.FromMilliseconds(200) }).CollectAsync(CancellationToken.None));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("ERROR: (AuthorizationFailed) The client 'ops@example.test' with object id '0f0f' does not have authorization.", "AuthorizationFailed")]
    [InlineData("ERROR: Operation returned an invalid status 'Not Found'\nCode: ResourceGroupNotFound\nMessage: Resource group 'x' could not be found.", "ResourceGroupNotFound")]
    [InlineData("ERROR: something went wrong", null)]
    public void Reads_only_the_error_code_from_azure_cli_output(string errors, string? code) =>
        Assert.Equal(code, AzureRequestException.ReadCliErrorCode(errors));

    [Fact]
    public void Ignores_history_files_whose_names_hold_an_impossible_time()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, SnapshotHistory.FolderName)).FullName;
            File.WriteAllText(Path.Combine(folder, "snapshot-20261399T000000000Z-abcdefabcdef.json"), "{}");
            File.WriteAllText(Path.Combine(folder, "snapshot-20261130T120000000Z-0123456789ab.json"), "{}");

            var entry = Assert.Single(SnapshotHistory.List(Path.Combine(root, "snapshot.json")));

            Assert.Equal("0123456789ab", entry.Fingerprint);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static AzureRequestException Throttled() => new("Simulated throttling.", "Azure Resource Manager", 429, "RateLimiting", "req-1", null,
        4, transient: true);

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, int Id, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, eventId.Id, formatter(state, exception)));
    }
}
