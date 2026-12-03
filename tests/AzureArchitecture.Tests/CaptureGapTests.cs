using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

// A part of Azure that a capture couldn't read must not show up as a change.
public sealed class CaptureGapTests
{
    private static readonly CollectorOptions Quick = new() { RetryPause = TimeSpan.FromMilliseconds(10) };

    // Captures the simulated estate with the reads that match the filter failing, transiently or not, a given number of times.
    private static async Task<(AzureSnapshot Snapshot, int Failures)> CaptureAsync(AzureCliReplay replay, Func<string, bool> fails,
        bool transient = false, int times = int.MaxValue, CollectorOptions? options = null)
    {
        var failures = 0;
        ReadAzureCli read = (token, arguments) =>
        {
            if (fails(string.Join(' ', arguments)) && Interlocked.Increment(ref failures) <= times)
                throw transient
                    ? new AzureRequestException("Simulated outage.", "Azure Resource Manager", 503, "ServiceUnavailable", "req-1", null, 4, transient: true)
                    : new InvalidOperationException("Simulated refusal.");
            return replay.ReadAsync(token, arguments);
        };
        var snapshot = await new AzureCollector(read, 6, options ?? Quick).CollectAsync(CancellationToken.None);
        return (snapshot, failures);
    }

    // The gap a failed read added. The simulated estate has gaps of its own, such as elastic pools it can't list.
    private static CaptureGap NewGap(AzureSnapshot good, AzureSnapshot bad) => Assert.Single((bad.Gaps ?? []).Except(good.Gaps ?? []));

    private static Func<string, bool> Reads(string fragment) => request => request.Contains(fragment, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task Does_not_report_resources_and_access_a_capture_could_not_read_as_removed_or_added()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (bad, _) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"));

        var gap = NewGap(good, bad);
        Assert.Equal((ArmScope.SubscriptionKey("11111111-1111-4111-8111-111111111111"), CaptureGap.RoleAssignments, false),
            (gap.Scope, gap.Type, gap.Transient));
        var forward = SnapshotDiff.Compare(good, bad);
        var backward = SnapshotDiff.Compare(bad, good);

        Assert.True(forward.IsEmpty);
        Assert.True(backward.IsEmpty);
        Assert.Equal((1, 3), (forward.Uncompared!.Resources, forward.Uncompared.Links));
        Assert.Equal(["This capture: " + gap.Description], forward.Uncompared.Reasons);
        Assert.Equal(["Earlier capture: " + gap.Description], backward.Uncompared!.Reasons);
        Assert.True(SecurityChanges.Compare(good, bad).IsEmpty);
    }

    [Fact]
    public async Task Still_reports_real_changes_outside_what_a_capture_could_not_read()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (bad, _) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"));
        var gone = bad.Resources.First(resource => resource.Name == "order-routing-api");
        bad = bad with
        {
            Resources = bad.Resources.Where(resource => resource != gone).ToArray(),
            Connections = bad.Connections.Where(link => !link.From.Equals(gone.Id, StringComparison.OrdinalIgnoreCase) &&
                !link.To.Equals(gone.Id, StringComparison.OrdinalIgnoreCase)).ToArray()
        };

        var diff = SnapshotDiff.Compare(good, bad);

        Assert.Equal("order-routing-api", Assert.Single(diff.Removed).Name);
        Assert.NotEmpty(diff.RemovedLinks);
        Assert.All(diff.RemovedLinks, link => Assert.True(link.From.Equals(gone.Id, StringComparison.OrdinalIgnoreCase) ||
            link.To.Equals(gone.Id, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Reads_again_what_failed_transiently_and_keeps_no_gap_when_the_second_try_succeeds()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (recovered, failures) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"),
            transient: true, times: 1);

        Assert.Equal(2, failures);
        Assert.Equal(good.Gaps, recovered.Gaps);
        Assert.Equal(good.Notices, recovered.Notices);
        Assert.Equal(good.Connections, recovered.Connections);
        Assert.Equal(SnapshotHistory.Fingerprint(good), SnapshotHistory.Fingerprint(recovered));
    }

    // Reads the simulated estate with the evidence container listing throttled the first given number of times, with Azure
    // asking for a wait longer than a single request may stall for. Returns when each listing was sent.
    private static async Task<(AzureSnapshot Snapshot, DateTimeOffset[] Attempts)> CaptureThrottledAsync(TimeSpan wait, CollectorOptions options,
        int times = 1)
    {
        var replay = new AzureCliReplay();
        var attempts = new ConcurrentQueue<DateTimeOffset>();
        ReadAzureCli read = (token, arguments) =>
        {
            if (string.Join(' ', arguments).Contains("stnorthstarevidence/blobServices/default/containers", StringComparison.OrdinalIgnoreCase))
            {
                attempts.Enqueue(DateTimeOffset.UtcNow);
                if (attempts.Count <= times)
                    throw new AzureRequestException("Simulated throttling.", "Azure Resource Manager", 429, "TooManyRequests", "req-1", null, 1,
                        transient: true) { RetryAt = DateTimeOffset.UtcNow + wait };
            }
            return replay.ReadAsync(token, arguments);
        };
        var snapshot = await new AzureCollector(read, 6, options).CollectAsync(CancellationToken.None);
        return (snapshot, attempts.ToArray());
    }

    [Fact]
    public async Task Waits_as_long_as_azure_asks_before_reading_a_throttled_collection_again()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        var (recovered, attempts) = await CaptureThrottledAsync(TimeSpan.FromMilliseconds(500), Quick);

        Assert.Equal(2, attempts.Length);
        Assert.True(attempts[1] - attempts[0] >= TimeSpan.FromMilliseconds(500),
            $"Tried again after {(attempts[1] - attempts[0]).TotalMilliseconds} ms.");
        Assert.Equal(good.Gaps, recovered.Gaps);
        Assert.Equal(good.Notices, recovered.Notices);
        Assert.Equal(SnapshotHistory.Fingerprint(good), SnapshotHistory.Fingerprint(recovered));
    }

    [Fact]
    public async Task Does_not_wait_longer_than_the_limit_for_a_throttled_read()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        var (bad, attempts) = await CaptureThrottledAsync(TimeSpan.FromMinutes(5), Quick with { MaxThrottleWait = TimeSpan.FromSeconds(1) });

        Assert.Single(attempts);
        var gap = NewGap(good, bad);
        Assert.Equal(("Microsoft.Storage/storageAccounts/blobServices/containers", true), (gap.Type, gap.Transient));
        Assert.Contains(bad.Notices, notice => notice.EndsWith("Azure Resource Manager throttled the request (TooManyRequests).", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Does_not_wait_out_throttling_when_the_capture_would_run_out_of_time()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        // Two minutes are kept for the rest of the capture, which leaves 30 seconds to wait.
        var (bad, attempts) = await CaptureThrottledAsync(TimeSpan.FromSeconds(40), Quick with { Timeout = TimeSpan.FromMinutes(2.5) });

        Assert.Single(attempts);
        Assert.True(NewGap(good, bad).Transient);
    }

    [Fact]
    public async Task Still_reads_again_what_failed_briefly_when_little_of_the_time_limit_is_left()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        // Less than the two minutes kept back for waiting out throttling.
        var (recovered, failures) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"),
            transient: true, times: 1, options: Quick with { Timeout = TimeSpan.FromSeconds(90) });

        Assert.Equal(2, failures);
        Assert.Equal(good.Gaps, recovered.Gaps);
    }

    [Fact]
    public async Task Keeps_a_transient_gap_out_of_the_history_but_archives_a_lasting_one()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (transient, failures) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"), transient: true);
        var (lasting, _) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleAssignments"));
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "snapshot.json");

        Assert.Equal(2, failures);
        Assert.True(NewGap(good, transient).Transient);
        Assert.Contains(transient.Notices, notice => notice.EndsWith("Azure Resource Manager answered HTTP 503 (ServiceUnavailable) after 4 attempts.",
            StringComparison.Ordinal));
        Assert.False(await SnapshotHistory.ArchiveAsync(path, transient, 10, CancellationToken.None));
        Assert.True(await SnapshotHistory.ArchiveAsync(path, lasting, 10, CancellationToken.None));
    }

    [Fact]
    public async Task Does_not_report_settings_or_links_of_a_resource_whose_details_could_not_be_read()
    {
        var good = await new AzureCliReplay { ResourceGraphAvailable = false }.CaptureAsync(CancellationToken.None);
        var app = good.Resources.Single(resource => resource.Name == "order-routing-api");
        var (bad, _) = await CaptureAsync(new AzureCliReplay { ResourceGraphAvailable = false }, Reads("resource show --ids " + app.Id));

        var gap = NewGap(good, bad);
        var diff = SnapshotDiff.Compare(good, bad);

        Assert.Equal((app.Id, (string?)null), (gap.Scope, gap.Type));
        Assert.NotEqual(app.Settings, bad.Resources.Single(resource => resource.Id == app.Id).Settings);
        // The simulated inventory rows carry no tags, unlike Azure's, so only settings and links are checked here.
        Assert.DoesNotContain(diff.Changed, change => change.Fields.Contains("Settings"));
        Assert.Empty(diff.RemovedLinks);
        Assert.Empty(diff.Removed);
        Assert.True(diff.Uncompared!.Links > 0);
        Assert.True(SecurityChanges.Compare(good, bad).IsEmpty);
    }

    [Fact]
    public async Task Does_not_report_children_of_a_collection_that_could_not_be_read()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (bad, _) = await CaptureAsync(new AzureCliReplay(), Reads("sb-northstar-orders/queues"));

        var gap = NewGap(good, bad);
        var diff = SnapshotDiff.Compare(good, bad);

        Assert.Equal("Microsoft.ServiceBus/namespaces/queues", gap.Type);
        Assert.True(good.Resources.Length > bad.Resources.Length);
        Assert.True(diff.IsEmpty);
        Assert.True(diff.Uncompared!.Resources > 0);
    }

    [Fact]
    public async Task Matches_access_links_by_their_ends_when_role_names_could_not_be_read()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (bad, _) = await CaptureAsync(new AzureCliReplay(), Reads("Microsoft.Authorization/roleDefinitions"));

        var diff = SnapshotDiff.Compare(good, bad);

        Assert.Contains(bad.Connections, link => link.Kind == ConnectionKind.Access && link.Channel == "Role assignment");
        Assert.True(diff.IsEmpty);
        Assert.Contains(diff.Uncompared!.Reasons, reason => reason.StartsWith("This capture: Role definitions unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Does_not_resolve_recommendations_from_a_source_that_could_not_be_read()
    {
        var good = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (bad, _) = await CaptureAsync(new AzureCliReplay(), Reads("securityresources"));

        Assert.Contains(good.Recommendations!, item => item.Source == RecommendationSource.Defender && item.Category == "Security");
        Assert.DoesNotContain(bad.Recommendations!, item => item.Source == RecommendationSource.Defender);
        Assert.Empty(SecurityChanges.Compare(good, bad).ResolvedRecommendations);
    }

    [Fact]
    public async Task Reads_version_5_captures_as_captures_without_gaps()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var node = JsonSerializer.SerializeToNode(snapshot with { Telemetry = new TelemetryWindow(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2) },
            AzureSnapshot.Json)!.AsObject();
        node["version"] = 5;
        node["gaps"] = new JsonArray(new JsonObject { ["scope"] = "", ["description"] = "ignored", ["transient"] = false });
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "snapshot.json");
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var upgraded = await SnapshotFile.ReadAsync(path, CancellationToken.None);

        Assert.Equal(AzureSnapshot.CurrentVersion, upgraded.Version);
        Assert.Null(upgraded.Gaps);
        Assert.Equal(2, upgraded.Telemetry!.UnmatchedCalls);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
