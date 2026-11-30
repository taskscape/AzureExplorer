using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Topology;
using Microsoft.Extensions.Logging;

const string Usage = "Usage: Collector [--output <snapshot.json>] [--watch <seconds>] [--parallelism <1–16>]\n" +
    "                 [--subscription <id or name>]... [--management-group <id>] [--tag-keys <key,key|*|none>]\n" +
    "                 [--history <0–10000>] [--cost-days <0–365>] [--change-days <0–14>] [--telemetry-days <0–30>]\n" +
    "                 [--transport <http|cli>] [--timeout <1–240 minutes>]\n" +
    "                 [--log-level <trace|debug|information|warning|error|none>] [--log-format <text|json>]\n" +
    "Exit codes: 0 saved, 1 failed, 2 invalid arguments, 3 Azure CLI needs a new sign-in,\n" +
    "            4 Azure was throttling, unreachable or too slow (try again later).";

const int Failed = 1, InvalidArguments = 2, SignInRequired = 3, TryLater = 4;

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(Usage);
    return 0;
}

var output = Path.Combine("data", "snapshot.json");
var interval = 0;
var parallelism = 6;
var history = 100;
var subscriptions = new List<string>();
var tags = TagFilter.Default;
string? managementGroup = null;
var costDays = 0;
var changeDays = 0;
var telemetryDays = 0;
var transport = "http";
var timeoutMinutes = 30;
var logLevel = LogLevel.Warning;
var logFormat = "text";
for (var index = 0; index < args.Length; index += 2)
{
    if (index + 1 < args.Length)
    {
        var value = args[index + 1];
        switch (args[index])
        {
            case "--output" when !string.IsNullOrWhiteSpace(value): output = value; continue;
            case "--watch" when int.TryParse(value, out interval) && interval >= 15: continue;
            case "--parallelism" when int.TryParse(value, out parallelism) && parallelism is >= 1 and <= 16: continue;
            case "--history" when int.TryParse(value, out history) && history is >= 0 and <= 10_000: continue;
            case "--subscription" when !string.IsNullOrWhiteSpace(value): subscriptions.Add(value); continue;
            case "--tag-keys" when !string.IsNullOrWhiteSpace(value): tags = TagFilter.Parse(value); continue;
            case "--management-group" when !string.IsNullOrWhiteSpace(value): managementGroup = value.Trim(); continue;
            case "--cost-days" when int.TryParse(value, out costDays) && costDays is >= 0 and <= 365: continue;
            case "--change-days" when int.TryParse(value, out changeDays) && changeDays is >= 0 and <= AzureCollector.MaximumChangeDays: continue;
            case "--telemetry-days" when int.TryParse(value, out telemetryDays) && telemetryDays is >= 0 and <= ObservedCalls.MaximumDays: continue;
            case "--transport" when value is "http" or "cli": transport = value; continue;
            case "--timeout" when int.TryParse(value, out timeoutMinutes) && timeoutMinutes is >= 1 and <= 240: continue;
            case "--log-level" when Enum.TryParse(value, ignoreCase: true, out logLevel) && Enum.IsDefined(logLevel): continue;
            case "--log-format" when value is "text" or "json": logFormat = value; continue;
        }
    }

    Console.Error.WriteLine("Invalid arguments. Use --help for usage. The minimum watch interval is 15 seconds.");
    return InvalidArguments;
}

// Log lines go to standard error, so standard output keeps only the one-line result of each capture.
using var logging = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(logLevel);
    if (logFormat == "json")
        builder.AddJsonConsole(options => options.IncludeScopes = true);
    else
        builder.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.IncludeScopes = logLevel <= LogLevel.Debug;
            options.TimestampFormat = "HH:mm:ss ";
        });
    builder.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
});
var log = logging.CreateLogger("Collector");

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};

try
{
    output = Path.GetFullPath(output);
    using var rest = transport == "http" ? new AzureRestTransport(logger: logging.CreateLogger<AzureRestTransport>()) : null;
    ReadAzureCli read = rest is not null ? rest.ReadAsync : new AzureCli(logging.CreateLogger<AzureCli>()).ReadAsync;
    var collector = new AzureCollector(read, parallelism, new CollectorOptions
    {
        Subscriptions = subscriptions, ManagementGroup = managementGroup, Tags = tags, Costs = costDays > 0, CostDays = Math.Max(1, costDays),
        ChangeDays = changeDays, TelemetryDays = telemetryDays, Timeout = TimeSpan.FromMinutes(timeoutMinutes)
    }, logging.CreateLogger<AzureCollector>());
    do
    {
        try
        {
            var snapshot = await collector.CollectAsync(stopping.Token);
            await SnapshotFile.PublishAsync(output, snapshot, stopping.Token);
            var archived = await SnapshotHistory.ArchiveAsync(output, snapshot, history, stopping.Token);

            Console.WriteLine($"[{snapshot.CapturedAt:u}] {snapshot.Resources.Count(r => !r.External)} resources, " +
                $"{snapshot.Groups.Length} resource groups, {snapshot.Connections.Length} Azure links in " +
                $"{snapshot.Subscriptions.Length} subscription(s). Saved {output}{(archived ? " and archived a changed topology" : "")}.");
            foreach (var notice in snapshot.Notices)
                Console.Error.WriteLine(notice);
        }
        catch (Exception error) when (error is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            // Anything a capture throws ends that capture, not the watch.
            Console.Error.WriteLine("Snapshot failed. " + Explain(error));
            if (error is not (IOException or UnauthorizedAccessException or JsonException or InvalidOperationException))
                log.LogError(error, "Unexpected failure while capturing or saving the snapshot.");
            else
                log.LogDebug(error, "Snapshot failed.");
            if (interval == 0)
                return ExitCode(error);
        }

        if (interval > 0)
            await Task.Delay(TimeSpan.FromSeconds(interval), stopping.Token);
    } while (interval > 0);

    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    return 0;
}
catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return Failed;
}

static string Explain(Exception error) => error switch
{
    AzureSignInException or AzureCaptureTimeoutException => error.Message,
    AzureRequestException { Transient: true } request => request.Explanation + " Try again later.",
    AzureRequestException request => $"{request.Explanation} Check Azure CLI sign-in, permissions and the output path.",
    IOException or UnauthorizedAccessException or JsonException or InvalidOperationException =>
        $"Check Azure CLI sign-in, permissions and the output path. ({error.Message})",
    _ => $"An unexpected {error.GetType().Name} occurred. Run with --log-level debug for details."
};

static int ExitCode(Exception error) => error switch
{
    AzureSignInException => SignInRequired,
    AzureCaptureTimeoutException or AzureRequestException { Transient: true } => TryLater,
    _ => Failed
};
