using System.Text.Json;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

public sealed class SnapshotTests
{
    private const string Subscription = "/subscriptions/11111111-1111-4111-8111-111111111111";
    private const string Sql = Subscription + "/resourceGroups/rg-northstar-data/providers/Microsoft.Sql/servers/order-sql";

    [Theory]
    [InlineData(Sql + "/databases/orders", "orders", "Microsoft.Sql/servers/databases", "rg-northstar-data", Sql)]
    [InlineData(Sql + "/providers/Microsoft.Insights/diagnosticSettings/diagnostics", "diagnostics", "Microsoft.Insights/diagnosticSettings", "rg-northstar-data", Sql)]
    [InlineData(Subscription + "/providers/Microsoft.Consumption/budgets/operations", "operations", "Microsoft.Consumption/budgets", "", null)]
    [InlineData(Subscription + "/providers/TopologyResourceManager/diagnosticSettings/export", "export", "Microsoft.Insights/diagnosticSettings", "", null)]
    public void Parses_resource_scopes_extension_parents_and_legacy_namespaces(string id, string name, string type, string group, string? parent)
    {
        Assert.True(ArmId.TryParse(id, out var result));
        Assert.Equal((name, type, group, parent), (result.Name, result.Type, result.Group, result.ParentId));
        Assert.True(ArmId.TryParse(id[1..] + "/", out var normalized));
        Assert.Equal(result.Id, normalized.Id);
    }

    [Theory]
    [InlineData("https://example.invalid/orders")]
    [InlineData("/subscriptions/bad/providers/Microsoft.Sql/servers/orders")]
    [InlineData(Sql + "/databases")]
    [InlineData(Sql + "/databases/..")]
    [InlineData(Sql + "/databases/orders?version=1")]
    [InlineData(Sql + "/databases/orders\n")]
    public void Rejects_unsupported_or_malformed_arm_ids(string value) => Assert.False(ArmId.TryParse(value, out _));

    [Fact]
    public async Task Publishes_and_replaces_snapshots_without_damaging_the_previous_file_on_cancellation()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "nested", "snapshot.json");
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        await SnapshotFile.PublishAsync(path, snapshot, CancellationToken.None);
        var first = await File.ReadAllTextAsync(path);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SnapshotFile.PublishAsync(path,
            snapshot with { Subscription = "Should not be published" }, cancelled.Token));
        Assert.Equal(first, await File.ReadAllTextAsync(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!)));

        var updated = snapshot with { CapturedAt = snapshot.CapturedAt.AddMinutes(1) };
        await SnapshotFile.PublishAsync(path, updated, CancellationToken.None);
        var loaded = JsonSerializer.Deserialize<AzureSnapshot>(await File.ReadAllTextAsync(path), AzureSnapshot.Json)!;
        Assert.Equal(updated.CapturedAt, loaded.CapturedAt);
        Assert.Equal(updated.Connections, loaded.Connections);
        Assert.Equal(updated.Resources, loaded.Resources);
        Assert.Equal(updated.Groups, loaded.Groups);
    }
}
