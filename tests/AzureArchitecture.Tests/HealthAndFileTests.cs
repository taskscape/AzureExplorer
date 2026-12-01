using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AzureArchitecture.Tests;

public sealed class HealthAndFileTests
{
    private static async Task<(HttpStatusCode Status, JsonElement Body)> HealthAsync(SimulationHost host)
    {
        using var client = new HttpClient { BaseAddress = new Uri(host.Address) };
        using var response = await client.GetAsync(TopologyHealth.Path);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    [Fact]
    public async Task Reports_healthy_while_a_readable_snapshot_is_shown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var host = await SimulationHost.StartAsync(0, timeout.Token, autoAnalyse: false);

        var (status, body) = await HealthAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.Equal(host.RefreshService.Current.Snapshot!.CapturedAt, body.GetProperty("snapshotCapturedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Reports_degraded_without_a_snapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var host = await SimulationHost.StartAsync(0, timeout.Token, includeSnapshot: false, autoAnalyse: false);

        var (status, body) = await HealthAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Degraded", body.GetProperty("status").GetString());
        Assert.Equal("No snapshot has been published yet.", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Reports_degraded_when_the_snapshot_is_stale()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var host = await SimulationHost.StartAsync(0, timeout.Token, autoAnalyse: false,
            arguments: ["--Architecture:StaleAfterMinutes", "60"]);
        var old = host.RefreshService.Current.Snapshot! with { CapturedAt = DateTimeOffset.UtcNow.AddHours(-2) };

        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, old, timeout.Token);
        while (host.RefreshService.Current.Snapshot!.CapturedAt != old.CapturedAt)
            await Task.Delay(50, timeout.Token);
        var (_, body) = await HealthAsync(host);

        Assert.Equal("Degraded", body.GetProperty("status").GetString());
        Assert.Equal("The snapshot is older than 60 minute(s).", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Reports_degraded_after_a_failed_refresh_and_healthy_after_a_good_one()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var fail = true;
        var azure = new AzureCliReplay();
        await using var host = await SimulationHost.StartAsync(0, timeout.Token, autoAnalyse: false, configure: builder =>
            builder.Services.Replace(ServiceDescriptor.Singleton<CaptureAzureSnapshot>(token => fail
                ? throw new AzureRequestException("Simulated outage.", "Azure Resource Graph", 503, null, null, null, 4, transient: true)
                : azure.CaptureAsync(token))));

        await host.RefreshService.RefreshAzureAsync(timeout.Token);
        var (failedStatus, failed) = await HealthAsync(host);
        fail = false;
        await host.RefreshService.RefreshAzureAsync(timeout.Token);
        var (_, recovered) = await HealthAsync(host);

        Assert.Equal(HttpStatusCode.OK, failedStatus);
        Assert.Equal("The last Refresh Azure failed.", failed.GetProperty("reason").GetString());
        Assert.Equal("Healthy", recovered.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Says_when_log_analytics_returned_only_part_of_the_calls()
    {
        var replay = new AzureCliReplay { Options = new() { TelemetryDays = 7 } };
        var complete = await replay.CaptureAsync(CancellationToken.None);
        ReadAzureCli partial = async (token, arguments) =>
        {
            var response = await replay.ReadAsync(token, arguments);
            if (!arguments.Contains("--resource"))
                return response;
            var node = JsonNode.Parse(response.GetRawText())!.AsObject();
            node["error"] = JsonNode.Parse("""
                {"code":"PartialError","message":"There were some errors when processing your query.",
                 "details":[{"code":"EngineError","message":"Query result set has exceeded the internal limit.",
                   "innererror":{"code":"E_QUERY_RESULT_SET_TOO_LARGE","message":"Too large."}}]}
                """);
            return JsonSerializer.SerializeToElement(node);
        };

        var snapshot = await new AzureCollector(partial, 6, replay.Options).CollectAsync(CancellationToken.None);

        Assert.Contains(snapshot.Notices, notice => notice.EndsWith(
            "may be incomplete. Log Analytics returned only part of the result (E_QUERY_RESULT_SET_TOO_LARGE).", StringComparison.Ordinal));
        // The rows that did come back are still drawn.
        Assert.Equal(complete.Connections.Count(link => link.Source == EvidenceSource.Telemetry),
            snapshot.Connections.Count(link => link.Source == EvidenceSource.Telemetry));
    }

    [Fact]
    public void Treats_a_log_analytics_answer_without_an_error_as_complete() =>
        Assert.Null(ObservedCalls.PartialError(JsonSerializer.SerializeToElement(new { tables = Array.Empty<object>() })));

    [Fact]
    public async Task Saves_the_snapshot_once_another_program_lets_go_of_it()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(root, "snapshot.json");
            var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
            await SnapshotFile.PublishAsync(path, snapshot, CancellationToken.None);
            var newer = snapshot with { CapturedAt = snapshot.CapturedAt.AddMinutes(1) };

            // Like a virus scanner, hold the file open without letting it be replaced, then let go.
            Task publish;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                publish = SnapshotFile.PublishAsync(path, newer, CancellationToken.None);
                await Task.Delay(300);
            }
            await publish;

            Assert.Equal(newer.CapturedAt, (await SnapshotFile.ReadAsync(path, CancellationToken.None)).CapturedAt);
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
