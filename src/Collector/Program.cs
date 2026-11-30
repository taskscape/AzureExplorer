using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Topology;

const string Usage = "Usage: Collector [--output <snapshot.json>] [--watch <seconds>] [--parallelism <1–16>]\n" +
    "                 [--subscription <id or name>]... [--management-group <id>] [--tag-keys <key,key|*|none>]\n" +
    "                 [--history <0–10000>] [--cost-days <0–365>] [--change-days <0–14>] [--telemetry-days <0–30>]\n" +
    "                 [--transport <http|cli>]";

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
        }
    }

    Console.Error.WriteLine("Invalid arguments. Use --help for usage. The minimum watch interval is 15 seconds.");
    return 2;
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};

try
{
    output = Path.GetFullPath(output);
    using var rest = transport == "http" ? new AzureRestTransport() : null;
    ReadAzureCli read = rest is not null ? rest.ReadAsync : new AzureCli().ReadAsync;
    var collector = new AzureCollector(read, parallelism, new CollectorOptions
    {
        Subscriptions = subscriptions, ManagementGroup = managementGroup, Tags = tags, Costs = costDays > 0, CostDays = Math.Max(1, costDays),
        ChangeDays = changeDays, TelemetryDays = telemetryDays
    });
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine(error is AzureSignInException ? $"Snapshot failed. {error.Message}"
                : $"Snapshot failed. Check Azure CLI sign-in, permissions and the output path. ({error.Message})");
            if (interval == 0)
                return 1;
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
    return 1;
}
