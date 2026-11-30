using System.Text.Json;
using System.Text.Json.Nodes;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Explorer;
using AzureArchitecture.Visualiser.Services;

namespace AzureArchitecture.Tests;

public sealed class TelemetryTests
{
    private const string Tenant = "77777777-7777-4777-8777-777777777777";

    [Theory]
    [InlineData("tcp:sql-a.database.windows.net,1433 | orders", "sql-a.database.windows.net", "orders")]
    [InlineData("sb://bus.servicebus.windows.net/ | deliveries", "bus.servicebus.windows.net", "deliveries")]
    [InlineData("bus.servicebus.windows.net/deliveries", "bus.servicebus.windows.net", "deliveries")]
    [InlineData("STEVIDENCE.blob.core.windows.net:443", "stevidence.blob.core.windows.net", null)]
    [InlineData("api.partner.example.", "api.partner.example", null)]
    public void Reads_the_host_and_entity_from_a_dependency_target(string target, string host, string? entity)
    {
        Assert.Equal((host, entity), ObservedCalls.ParseTarget(target));
    }

    [Fact]
    public async Task Links_callers_to_captured_resources_and_only_counts_calls_to_anything_else()
    {
        var snapshot = await new AzureCliReplay { Options = new() { TelemetryDays = 7 } }.CaptureAsync(CancellationToken.None);

        var observed = snapshot.Connections.Where(link => link.Source == EvidenceSource.Telemetry)
            .Select(link => (Name(snapshot, link.From), Name(snapshot, link.To), link.Kind, link.Channel, link.Calls)).ToArray();
        Assert.Equal([
            ("appi-order-routing", "fulfillment-db", ConnectionKind.Dependency, "SQL calls", new CallStats(300, 0)),
            ("fulfillment-worker", "fulfillment-db", ConnectionKind.Dependency, "SQL calls", new CallStats(96500, 3)),
            ("fulfillment-worker", "stnorthstarevidence", ConnectionKind.Dependency, "Azure blob calls", new CallStats(1840, 0)),
            ("order-routing-api", "order-intake", ConnectionKind.Dependency, "Azure Service Bus calls", new CallStats(48210, 12))
        ], observed.OrderBy(link => link.Item1, StringComparer.Ordinal).ThenBy(link => link.Item2, StringComparer.Ordinal));
        Assert.All(snapshot.Connections.Where(link => link.Source == EvidenceSource.Telemetry),
            link => Assert.Equal(Name(snapshot, link.From) == "appi-order-routing"
                ? "Application Insights appi-order-routing, from an app not matched to a captured Azure resource"
                : "Application Insights appi-order-routing", link.Evidence));

        // The nightly export runs outside Azure, so its calls to a captured database are drawn from the Application
        // Insights resource it reports to, without its role name. The partner API is only counted, a call to itself
        // is ignored, and no host is kept.
        Assert.Equal(5200, snapshot.Telemetry!.UnmatchedCalls);
        Assert.InRange(snapshot.Telemetry.To - snapshot.Telemetry.From, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        var text = JsonSerializer.Serialize(snapshot, AzureSnapshot.Json);
        Assert.DoesNotContain("partner-carrier", text);
        Assert.DoesNotContain("nightly-export", text);
        Assert.DoesNotContain("database.windows.net", text);
        Assert.True(snapshot.IsValid());
    }

    [Fact]
    public async Task Reads_no_telemetry_unless_asked_and_reports_a_refused_workspace()
    {
        var quiet = new AzureCliReplay();
        var plain = await quiet.CaptureAsync(CancellationToken.None);
        Assert.Null(plain.Telemetry);
        Assert.DoesNotContain(plain.Connections, link => link.Source == EvidenceSource.Telemetry);
        Assert.DoesNotContain(quiet.Requests, request => request.StartsWith("cloud show", StringComparison.Ordinal) ||
            request.Contains(AzureCliReplay.LogAnalytics, StringComparison.Ordinal));

        var refused = await new AzureCliReplay { Options = new() { TelemetryDays = 7 }, TelemetryAvailable = false }
            .CaptureAsync(CancellationToken.None);
        Assert.Null(refused.Telemetry);
        Assert.DoesNotContain(refused.Connections, link => link.Source == EvidenceSource.Telemetry);
        Assert.Contains(refused.Notices, notice => notice.StartsWith("Application Insights calls unavailable from law-northstar-operations.",
            StringComparison.Ordinal));
        Assert.Equal(plain.Connections, refused.Connections);
    }

    [Fact]
    public async Task Queries_log_analytics_over_https_with_its_own_token_and_refuses_other_hosts()
    {
        var expected = await new AzureCliReplay { Options = new() { TelemetryDays = 7 } }.CaptureAsync(CancellationToken.None);
        var http = new ArmHttpReplay(new AzureCliReplay { Options = new() { TelemetryDays = 7 } });
        using var transport = http.CreateTransport();

        var snapshot = await new AzureCollector(transport.ReadAsync, 6, new() { TelemetryDays = 7 }).CollectAsync(CancellationToken.None);

        Assert.Equal(expected.Connections, snapshot.Connections);
        Assert.Equal(expected.Telemetry!.UnmatchedCalls, snapshot.Telemetry!.UnmatchedCalls);
        Assert.Equal(["account list", "cloud show",
            $"account get-access-token --resource https://management.core.windows.net/ --tenant {Tenant}",
            $"account get-access-token --resource {AzureCliReplay.LogAnalytics} --tenant {Tenant}"], http.CliRequests);
        Assert.Single(http.Requests, request => request.StartsWith("POST /v1/subscriptions/", StringComparison.Ordinal) &&
            request.EndsWith("/workspaces/law-northstar-operations/query", StringComparison.Ordinal));

        const string subscription = "11111111-1111-4111-8111-111111111111";
        // A token is only requested for the cloud's own Log Analytics origin, and only sent there.
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ReadAsync(CancellationToken.None,
            "rest", "--method", "post", "--url", "https://attacker.example/v1/query", "--resource", "https://attacker.example", "--body", "{}",
            "--subscription", subscription));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ReadAsync(CancellationToken.None,
            "rest", "--method", "post", "--url", "https://attacker.example/v1/query", "--resource", AzureCliReplay.LogAnalytics, "--body", "{}",
            "--subscription", subscription));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ReadAsync(CancellationToken.None,
            "rest", "--method", "post", "--url", AzureCliReplay.LogAnalytics + "/v1/query", "--body", "{}", "--subscription", subscription));
        Assert.Equal(4, http.CliRequests.Count);
    }

    [Fact]
    public async Task Keeps_observed_calls_out_of_the_fingerprint_and_comparison_and_upgrades_a_version_four_capture()
    {
        var snapshot = await new AzureCliReplay { Options = new() { TelemetryDays = 7 } }.CaptureAsync(CancellationToken.None);
        var configured = snapshot with
        {
            Connections = snapshot.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray(), Telemetry = null
        };

        Assert.Equal(SnapshotHistory.Fingerprint(configured), SnapshotHistory.Fingerprint(snapshot));
        Assert.True(SnapshotDiff.Compare(configured, snapshot).IsEmpty);

        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "snapshot.json");
        await SnapshotFile.PublishAsync(path, snapshot, CancellationToken.None);
        var loaded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(snapshot.Connections, loaded.Connections);
        Assert.Equal(snapshot.Telemetry, loaded.Telemetry);

        var previous = JsonSerializer.SerializeToNode(configured, AzureSnapshot.Json)!.AsObject();
        previous["version"] = 4;
        previous.Remove("telemetry");
        await File.WriteAllTextAsync(path, previous.ToJsonString());
        var upgraded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(AzureSnapshot.CurrentVersion, upgraded.Version);
        Assert.Null(upgraded.Telemetry);
        // A version 4 capture keeps its recommendations.
        Assert.Equal(configured.Recommendations, upgraded.Recommendations);
        Assert.Equal(configured.Connections, upgraded.Connections);
    }

    [Fact]
    public async Task Counts_callers_as_dependents_of_the_database_and_draws_observed_calls_as_data_paths()
    {
        var snapshot = await new AzureCliReplay { Options = new() { TelemetryDays = 7 } }.CaptureAsync(CancellationToken.None);
        var sql = snapshot.Resources.Single(resource => resource.Name == "sql-northstar-fulfillment");
        var without = new TopologyIndex(MapState.Empty with
        {
            Snapshot = snapshot with { Connections = snapshot.Connections.Where(link => link.Source != EvidenceSource.Telemetry).ToArray() }
        }, false, null, null);
        var index = new TopologyIndex(MapState.Empty with { Snapshot = snapshot }, false, null, null);

        // Configuration alone shows only the private endpoint that sends traffic to the server.
        Assert.Equal(1, without.Dependents(sql.Id));
        var worker = snapshot.Resources.Single(resource => resource.Name == "fulfillment-worker");
        var trace = new ExplorerModel(index, new ExplorerOptions { View = ExplorerView.ResourceMap, Selection = sql.Id, Trace = TraceMode.Impact });
        Assert.Contains(trace.Trace!.Reached, step => step.Node.Key == worker.Id && step.Distance == 1);
        Assert.True(index.Dependents(sql.Id) > without.Dependents(sql.Id));
        var flows = new ExplorerModel(index, new ExplorerOptions { View = ExplorerView.ResourceMap, FlowOnly = true });
        var observed = Assert.Single(flows.Layout.Arrows, arrow => arrow.Edge.Style == "observed" && arrow.Edge.To == sql.Id &&
            arrow.Edge.From == worker.Id);
        // An app outside Azure that writes to the database is affected too, through its Application Insights resource.
        var reporter = snapshot.Resources.Single(resource => resource.Name == "appi-order-routing");
        Assert.Contains(trace.Trace.Reached, step => step.Node.Key == reporter.Id && step.Distance == 1);
        Assert.Contains(flows.Layout.Arrows, arrow => arrow.Edge.Style == "observed" && arrow.Edge.From == reporter.Id && arrow.Edge.To == sql.Id);
        Assert.Contains(observed.Labels, label => label.StartsWith("SQL calls · ", StringComparison.Ordinal));
        Assert.Equal("Observed calls", Labels.Kind(observed.Edge.Links[0]));
    }

    private static string Name(AzureSnapshot snapshot, string id) => snapshot.Resources.Single(resource => resource.Id == id).Name;
}
