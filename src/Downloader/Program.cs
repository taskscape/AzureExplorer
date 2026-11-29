using System.Text.Json;
using AzureArchitecture.Downloader;
using AzureArchitecture.Topology;

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("Usage: Downloader [--output <snapshot.json>] [--watch <seconds>] [--parallelism <1–16>]");
    return 0;
}

var output = Path.Combine("data", "snapshot.json");
var interval = 0;
var parallelism = 6;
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
    var collector = new AzureCollector(new AzureCli(), parallelism);
    do
    {
        try
        {
            var snapshot = await collector.CollectAsync(stopping.Token);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = File.Create(temporary))
                    await JsonSerializer.SerializeAsync(stream, snapshot, Snapshot.Json, stopping.Token);
                File.Move(temporary, output, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            Console.WriteLine($"[{snapshot.CapturedAt:u}] {snapshot.Resources.Count(r => !r.External)} resources, " +
                $"{snapshot.Groups.Length} resource groups, {snapshot.Connections.Length} Azure links. Saved {output}");
            foreach (var notice in snapshot.Notices)
                Console.Error.WriteLine(notice);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Snapshot failed. Check Azure CLI sign-in, permissions and the output path. ({error.Message})");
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
