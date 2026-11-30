using System.Text.Json;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

public sealed class SnapshotHistoryTests
{
    [Fact]
    public async Task Upgrades_a_version_one_capture_and_rejects_unknown_versions()
    {
        using var directory = new TemporaryDirectory();
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var subscription = snapshot.Subscriptions[0].Id;
        var legacy = JsonSerializer.SerializeToNode(snapshot, AzureSnapshot.Json)!.AsObject();
        legacy["version"] = 1;
        legacy.Remove("subscriptions");
        legacy["subscription"] = "Northstar version one";
        legacy["subscriptionId"] = subscription;
        foreach (var group in legacy["groups"]!.AsArray())
        {
            group!.AsObject().Remove("subscriptionId");
            group.AsObject().Remove("tags");
        }
        var path = Path.Combine(directory.Path, "snapshot.json");
        await File.WriteAllTextAsync(path, legacy.ToJsonString());

        var upgraded = await SnapshotFile.ReadAsync(path, CancellationToken.None);

        Assert.Equal(new SubscriptionInfo(subscription, "Northstar version one"), Assert.Single(upgraded.Subscriptions));
        Assert.All(upgraded.Groups, group => Assert.Equal(subscription, group.SubscriptionId));
        Assert.Equal(snapshot.Resources, upgraded.Resources);
        Assert.Equal(snapshot.Connections, upgraded.Connections);

        legacy["version"] = AzureSnapshot.CurrentVersion + 1;
        await File.WriteAllTextAsync(path, legacy.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => SnapshotFile.ReadAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task Upgrades_a_version_two_capture_and_round_trips_settings_and_costs()
    {
        using var directory = new TemporaryDirectory();
        var snapshot = await new AzureCliReplay { Options = new() { Costs = true } }.CaptureAsync(CancellationToken.None);
        var path = Path.Combine(directory.Path, "snapshot.json");
        await SnapshotFile.PublishAsync(path, snapshot, CancellationToken.None);

        var loaded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(snapshot.Resources, loaded.Resources);
        Assert.Equal(snapshot.Costs!.Resources, loaded.Costs!.Resources);
        Assert.Equal((snapshot.Costs.From, snapshot.Costs.To), (loaded.Costs.From, loaded.Costs.To));

        var previous = JsonSerializer.SerializeToNode(snapshot, AzureSnapshot.Json)!.AsObject();
        previous["version"] = 2;
        previous.Remove("costs");
        foreach (var resource in previous["resources"]!.AsArray())
            resource!.AsObject().Remove("settings");
        await File.WriteAllTextAsync(path, previous.ToJsonString());

        var upgraded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(AzureSnapshot.CurrentVersion, upgraded.Version);
        Assert.Null(upgraded.Costs);
        Assert.All(upgraded.Resources, resource => Assert.Null(resource.Settings));
        Assert.Equal(snapshot.Connections, upgraded.Connections);
    }

    [Fact]
    public async Task Reports_setting_changes_and_ignores_cost_changes_in_the_topology_fingerprint()
    {
        var before = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var sql = Assert.Single(before.Resources, resource => resource.Name == "sql-northstar-fulfillment");
        var after = before with
        {
            Resources = before.Resources.Select(resource => resource.Id == sql.Id
                ? resource with { Settings = new SettingSet([new("publicNetworkAccess", "Enabled"), new("minimumTlsVersion", "1.2")]) }
                : resource).ToArray()
        };

        var change = Assert.Single(SnapshotDiff.Compare(before, after).Changed);
        Assert.Equal(["Settings"], change.Fields);
        Assert.Equal([new SettingChange("publicNetworkAccess", "Disabled", "Enabled")], change.SettingChanges);
        Assert.Equal(new ChangeSummary(0, 0, 1, 0, 0), SnapshotDiff.Compare(before, after).Summary);
        Assert.NotEqual(SnapshotHistory.Fingerprint(before), SnapshotHistory.Fingerprint(after));
        Assert.Equal(SnapshotHistory.Fingerprint(before), SnapshotHistory.Fingerprint(before with
        {
            Costs = new CostSummary(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 29), [new ResourceCost(sql.Id, 12m, "EUR")])
        }));
    }

    [Fact]
    public async Task Ignores_case_differences_that_azure_returns_between_captures_in_the_topology_fingerprint()
    {
        // Resource Graph returned microsoft.insights/components for a resource captured a minute earlier as
        // Microsoft.Insights/components, and a tag name as environment instead of Environment.
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "snapshot.json");
        var first = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var app = Assert.Single(first.Resources, resource => resource.Name == "order-routing-api");
        var upper = app.Id.ToUpperInvariant();
        var recased = first with
        {
            CapturedAt = first.CapturedAt.AddMinutes(1),
            Groups = first.Groups.Select(group => group with { Name = group.Name.ToUpperInvariant() }).ToArray(),
            Resources = first.Resources.Select(resource => resource.Id == app.Id
                ? resource with
                {
                    Id = upper, Type = resource.Type.ToLowerInvariant(), Location = resource.Location.ToUpperInvariant(),
                    Tags = new TagSet([new("ENVIRONMENT", "production"), new("Application", "commerce")])
                }
                : resource).Reverse().ToArray(),
            Connections = first.Connections.Select(link => link with
            {
                From = link.From == app.Id ? upper : link.From, To = link.To == app.Id ? upper : link.To
            }).Reverse().ToArray()
        };
        var tagged = first with
        {
            Resources = first.Resources.Select(resource => resource.Id == app.Id
                ? resource with { Tags = new TagSet([new("environment", "production"), new("application", "commerce")]) }
                : resource).ToArray()
        };
        var retagged = tagged with
        {
            Resources = tagged.Resources.Select(resource => resource.Id == app.Id
                ? resource with { Tags = new TagSet([new("environment", "Production"), new("application", "commerce")]) }
                : resource).ToArray()
        };

        Assert.Equal(SnapshotHistory.Fingerprint(tagged), SnapshotHistory.Fingerprint(recased));
        Assert.Empty(SnapshotDiff.Compare(tagged, recased).Changed);
        Assert.True(await SnapshotHistory.ArchiveAsync(path, tagged, 10, CancellationToken.None));
        Assert.False(await SnapshotHistory.ArchiveAsync(path, recased, 10, CancellationToken.None));
        // A tag value is case-sensitive, so changing one is still a change.
        Assert.NotEqual(SnapshotHistory.Fingerprint(tagged), SnapshotHistory.Fingerprint(retagged));
    }

    [Fact]
    public async Task Orders_links_that_differ_only_in_source_the_same_way_in_the_topology_fingerprint()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var link = snapshot.Connections[0];
        var documented = link with { Source = EvidenceSource.Documentation };

        Assert.Equal(SnapshotHistory.Fingerprint(snapshot with { Connections = [link, documented] }),
            SnapshotHistory.Fingerprint(snapshot with { Connections = [documented, link] }));
    }

    [Fact]
    public async Task Archives_each_changed_topology_once_and_keeps_only_the_newest_captures()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "snapshot.json");
        var first = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var second = Change(first, 2, resource => resource with { Sku = "P2v3" });
        var third = Change(second, 3, resource => resource with { Location = "northeurope" });

        Assert.True(await SnapshotHistory.ArchiveAsync(path, first, 2, CancellationToken.None));
        Assert.False(await SnapshotHistory.ArchiveAsync(path, first with
        {
            CapturedAt = first.CapturedAt.AddMinutes(1), Notices = ["Only a notice changed."]
        }, 2, CancellationToken.None));
        Assert.True(await SnapshotHistory.ArchiveAsync(path, second, 2, CancellationToken.None));
        Assert.True(await SnapshotHistory.ArchiveAsync(path, third, 2, CancellationToken.None));
        Assert.False(await SnapshotHistory.ArchiveAsync(path, Change(third, 4, resource => resource with { Sku = "P3v3" }), 0,
            CancellationToken.None));

        var entries = SnapshotHistory.List(path);
        Assert.Equal([SnapshotHistory.Fingerprint(third), SnapshotHistory.Fingerprint(second)], entries.Select(entry => entry.Fingerprint));
        Assert.Equal(2, Directory.EnumerateFiles(SnapshotHistory.FolderFor(path)).Count());
        Assert.Equal(second.Resources, (await SnapshotHistory.ReadAsync(path, entries[1].Name, CancellationToken.None)).Resources);
        await Assert.ThrowsAsync<InvalidDataException>(() => SnapshotHistory.ReadAsync(path, "../snapshot.json", CancellationToken.None));

        static AzureSnapshot Change(AzureSnapshot snapshot, int minutes, Func<TopologyResource, TopologyResource> change) => snapshot with
        {
            CapturedAt = snapshot.CapturedAt.AddMinutes(minutes),
            Resources = snapshot.Resources.Select(resource => resource.Name == "asp-northstar-commerce" ? change(resource) : resource).ToArray()
        };
    }

    [Fact]
    public async Task Compares_captures_by_resource_identity_settings_and_azure_relationships()
    {
        var before = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var plan = Assert.Single(before.Resources, resource => resource.Name == "asp-northstar-commerce");
        var removed = Assert.Single(before.Resources, resource => resource.Name == "rt-to-northstar-hub");
        var api = Assert.Single(before.Resources, resource => resource.Name == "order-routing-api");
        var added = new TopologyResource(plan.Id.Replace("Microsoft.Web/serverfarms/asp-northstar-commerce", "Microsoft.Cache/redis/orders-cache"),
            "orders-cache", "Microsoft.Cache/redis", plan.Group, "westeurope", null, null, "Standard");
        var cacheLink = new Connection(api.Id, added.Id, ConnectionKind.Dependency, "Session cache", EvidenceSource.Azure, "properties.cache");
        var after = before with
        {
            Resources = [.. before.Resources.Where(resource => resource.Id != removed.Id)
                .Select(resource => resource.Id == plan.Id ? resource with { Sku = "P2v3" } : resource), added],
            Connections = [.. before.Connections.Where(link => link.From != removed.Id && link.To != removed.Id), cacheLink]
        };

        var diff = SnapshotDiff.Compare(before, after);

        Assert.Equal([added], diff.Added);
        Assert.Equal([removed], diff.Removed);
        var change = Assert.Single(diff.Changed);
        Assert.Equal(["SKU"], change.Fields);
        Assert.Equal(("P1v3", "P2v3"), (change.Before.Sku, change.After.Sku));
        Assert.Equal([cacheLink], diff.AddedLinks);
        Assert.NotEmpty(diff.RemovedLinks);
        Assert.All(diff.RemovedLinks, link => Assert.True(link.From == removed.Id || link.To == removed.Id));
        Assert.True(SnapshotDiff.Compare(after, after).IsEmpty);
    }
}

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
            snapshot with { Subscriptions = [snapshot.Subscriptions[0] with { Name = "Should not be published" }] }, cancelled.Token));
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
