using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

public sealed class ReviewTests
{
    private const string Subscription = "11111111-1111-4111-8111-111111111111";

    [Fact]
    public async Task Classifies_zone_resilience_only_from_captured_zones_settings_and_storage_skus()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        (ZoneResilience, string) Classify(string name) => ResilienceReview.Classify(Find(snapshot, name));

        Assert.Equal((ZoneResilience.NotZoneRedundant, "Zone redundancy is turned off"), Classify("asp-northstar-commerce"));
        Assert.Equal(ZoneResilience.ZoneRedundant, Classify("sb-northstar-orders").Item1);
        Assert.Equal(ZoneResilience.ZoneRedundant, Classify("fulfillment-db").Item1);
        Assert.Equal((ZoneResilience.ZoneRedundant, "Standard_ZRS keeps copies in several zones"), Classify("stnorthstarevidence"));
        Assert.Equal((ZoneResilience.SingleZone, "Placed in zone 1 only"), Classify("disk-legacy-batch-os"));
        Assert.Equal(ZoneResilience.Unknown, Classify("eh-northstar-telemetry").Item1);

        var spread = Resource("Microsoft.Network/publicIPAddresses", "pip-spread") with
        {
            Settings = SettingSet.Read(JsonSerializer.SerializeToElement(new { zones = new[] { "3", "1", "2" }, properties = new { } }))
        };
        Assert.Equal((ZoneResilience.ZoneRedundant, "Spread across zones 1, 2, 3"), ResilienceReview.Classify(spread));
        Assert.Equal(ZoneResilience.NotZoneRedundant,
            ResilienceReview.Classify(Resource("Microsoft.Storage/storageAccounts", "stgeo") with { Sku = "Standard_RAGRS" }).Level);

        // Cosmos DB decides by its write region, whatever order the regions are listed in.
        var cosmos = SettingSet.Read(JsonSerializer.SerializeToElement(new
        {
            properties = new
            {
                locations = new object[]
                {
                    new { locationName = "North Europe", failoverPriority = 1, isZoneRedundant = true },
                    new { locationName = "West Europe", failoverPriority = 0, isZoneRedundant = false }
                }
            }
        }));
        Assert.Equal("zoneRedundant=false", cosmos?.ToString());

        // Zones don't apply to child resources, networks, identities, governance or global services.
        Assert.Equal((ZoneResilience.NotApplicable, "Runs where its parent resource runs"), Classify("order-intake"));
        Assert.Equal(ZoneResilience.NotApplicable, Classify("vnet-northstar-hub").Item1);
        Assert.Equal(ZoneResilience.NotApplicable, Classify("nsg-commerce-workers").Item1);
        Assert.Equal(ZoneResilience.NotApplicable, Classify("id-northstar-commerce").Item1);
        Assert.Equal(ZoneResilience.NotApplicable, Classify("afd-northstar-commerce").Item1);
        Assert.Equal(ZoneResilience.Unknown, Classify("law-northstar-operations").Item1);
        // An explicit setting on a child resource still decides.
        Assert.Equal(ZoneResilience.ZoneRedundant, Classify("fulfillment-db").Item1);
    }

    [Fact]
    public void Impact_reaches_senders_of_a_failed_receiver_but_not_monitoring_brokers_or_other_senders()
    {
        var api = Resource("Microsoft.Web/sites", "api");
        var bus = Resource("Microsoft.ServiceBus/namespaces", "bus");
        var worker = Resource("Microsoft.App/containerApps", "worker");
        var sql = Resource("Microsoft.Sql/servers", "sql");
        var sink = Resource("Microsoft.Web/sites", "status-sink");
        var publisher = Resource("Microsoft.Web/sites", "publisher");
        var insights = Resource("Microsoft.Insights/components", "appi");
        var workspace = Resource("Microsoft.OperationalInsights/workspaces", "law");
        Connection Flow(TopologyResource from, TopologyResource to, string channel) =>
            new(from.Id, to.Id, ConnectionKind.DataFlow, channel, EvidenceSource.Azure, "properties.test");
        var snapshot = new AzureSnapshot(AzureSnapshot.CurrentVersion, DateTimeOffset.UtcNow, [new SubscriptionInfo(Subscription, "Test")],
            [new ResourceGroup("rg-test", "westeurope", Subscription)], [api, bus, worker, sql, sink, publisher, insights, workspace],
            [
                Flow(api, bus, "Orders"), Flow(bus, worker, "Deliveries"), Flow(worker, sql, "Committed records"),
                Flow(worker, sink, "Status"), Flow(publisher, sink, "Prices"),
                new Connection(insights.Id, workspace.Id, ConnectionKind.DataFlow, "Application telemetry → Log Analytics",
                    EvidenceSource.Azure, "properties.WorkspaceResourceId")
            ], []);
        var index = new Visualiser.Components.Explorer.TopologyIndex(
            Visualiser.Services.MapState.Empty with { Snapshot = snapshot }, false, null, null);
        string[] Reached(TopologyResource root, Visualiser.Components.Explorer.TraceMode mode) =>
            new Visualiser.Components.Explorer.TraceGraph(snapshot.Connections.Select(link =>
                    (link.From, link.To, Visualiser.Components.Explorer.TraceGraph.Classify(link, index.FindAny))))
                .Distances(root.Id, mode).Keys.Where(id => id != root.Id).Select(id => id.Split('/')[^1]).Order().ToArray();

        // The worker can't commit its records when the database fails, so its status stops too. The status sink still
        // accepts prices, so the publisher isn't affected. Before, a database had no dependents at all.
        Assert.Equal(["status-sink", "worker"], Reached(sql, Visualiser.Components.Explorer.TraceMode.Impact));
        // The namespace holds deliveries while the worker is down, so a failed worker doesn't affect it or the API.
        Assert.Equal(["sql", "status-sink"], Reached(worker, Visualiser.Components.Explorer.TraceMode.Impact));
        // A failed namespace stops the API sending, and starves the worker and what it writes to.
        Assert.Equal(["api", "sql", "status-sink", "worker"], Reached(bus, Visualiser.Components.Explorer.TraceMode.Impact));
        Assert.Equal(4, index.Dependents(bus.Id));
        // Telemetry doesn't make an application depend on its workspace.
        Assert.Equal(0, index.Dependents(workspace.Id));
        // The worker relies on what delivers to it and what it delivers to, but not on another sender to the same sink.
        Assert.Equal(["api", "bus", "sql", "status-sink"], Reached(worker, Visualiser.Components.Explorer.TraceMode.Dependencies));
    }

    [Fact]
    public async Task Finds_resources_nothing_uses_and_empty_resource_groups_in_the_capture()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        var unused = UsageReview.Analyse(snapshot.Resources, snapshot.Connections);

        Assert.Equal([
            ("App Service plan without apps", "asp-northstar-legacy"),
            ("Unattached managed disk", "disk-legacy-batch-os")
        ], unused.Select(entry => (entry.Title, snapshot.Resources.Single(resource => resource.Id == entry.ResourceId).Name)));
        Assert.Equal(["rg-northstar-future"], UsageReview.EmptyGroups(snapshot).Select(group => group.Name));
    }

    [Fact]
    public void Counts_only_relationships_from_resources_that_would_use_a_candidate()
    {
        var plan = Resource("Microsoft.Web/serverfarms", "asp-alerted");
        var alert = Resource("Microsoft.Insights/metricAlerts", "cpu-alert");
        var assignment = new TopologyResource($"/subscriptions/{Subscription}/providers/Microsoft.Authorization/roleAssignments/a1", "a1",
            "Microsoft.Authorization/roleAssignments", "", "", null, null, null);
        var disk = Resource("Microsoft.Compute/disks", "disk-managed");
        var machine = Resource("Microsoft.Compute/virtualMachines", "vm-batch");
        var spare = Resource("Microsoft.Network/networkInterfaces", "nic-spare");
        var spareConfig = Child(spare, "ipConfigurations", "primary");
        var used = Resource("Microsoft.Network/networkInterfaces", "nic-used");
        var network = Resource("Microsoft.Network/virtualNetworks", "vnet");
        var subnet = Child(network, "subnets", "workloads");
        var balancer = Resource("Microsoft.Network/loadBalancers", "lb");
        var address = Resource("Microsoft.Network/publicIPAddresses", "pip-used");
        var identity = Resource("Microsoft.ManagedIdentity/userAssignedIdentities", "id-batch");
        var resources = new[] { plan, alert, assignment, disk, machine, spare, spareConfig, used, network, subnet, balancer, address, identity };
        Connection Link(TopologyResource from, TopologyResource to, ConnectionKind kind = ConnectionKind.Reference, string evidence = "properties.id") =>
            new(from.Id, to.Id, kind, "Test", EvidenceSource.Azure, evidence);

        var unused = UsageReview.Analyse(resources, [
            // Monitoring, governance and identity access describe the plan without using it.
            Link(alert, plan), Link(assignment, plan), Link(identity, plan, ConnectionKind.Access),
            // A disk managed by a machine is in use.
            Link(disk, machine, evidence: "managedBy"),
            // A network interface in a subnet and a load balancer pool, without a machine, is detached.
            Link(spareConfig, subnet, ConnectionKind.Dependency), Link(balancer, spareConfig),
            Link(machine, used, ConnectionKind.Dependency), Link(used, address)
        ]);

        Assert.Equal(["asp-alerted", "nic-spare"], unused.Select(entry => resources.Single(resource => resource.Id == entry.ResourceId).Name).Order());
    }

    [Fact]
    public async Task Compares_exposure_findings_and_security_recommendations_between_captures()
    {
        var current = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var baseline = SimulationHost.EarlierCapture(current);
        var exposed = current with
        {
            Resources = [.. current.Resources.Select(resource => resource.Name switch
            {
                "sb-northstar-orders" => resource with { Settings = new SettingSet([new("publicNetworkAccess", "Enabled")]) },
                "order-routing-api" => resource with { Settings = new SettingSet([new("httpsOnly", "false"), new("publicNetworkAccess", "Enabled")]) },
                _ => resource
            })]
        };

        var changes = SecurityChanges.Compare(baseline, exposed);

        var bus = Assert.Single(changes.Exposed);
        Assert.Equal(("sb-northstar-orders", Exposure.Private, Exposure.Public), (bus.Resource.Name, bus.Before, bus.After));
        Assert.Equal([("legacy-orders-cache", (Exposure?)null), ("sql-northstar-fulfillment", Exposure.Private)],
            changes.Closed.Select(change => (change.Resource.Name, change.After)));
        Assert.Equal(["Accepts plain HTTP"], changes.NewFindings.Select(finding => finding.Title));
        Assert.Empty(changes.ResolvedFindings);
        Assert.Equal(["SQL servers should have vulnerability assessment configured"], changes.NewRecommendations.Select(item => item.Title));
        Assert.Equal(["Azure Cache for Redis should use private link"], changes.ResolvedRecommendations.Select(item => item.Title));
        Assert.True(SecurityChanges.Compare(current, current).IsEmpty);
    }

    [Fact]
    public async Task Reads_defender_and_advisor_recommendations_for_the_captured_subscriptions_in_inventory_casing()
    {
        var replay = new AzureCliReplay();
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        var recommendations = Assert.IsType<AzureRecommendation[]>(snapshot.Recommendations);
        Assert.Equal(6, recommendations.Length);
        Assert.Equal(new AzureRecommendation(Find(snapshot, "sql-northstar-fulfillment").Id, RecommendationSource.Defender, "Security",
            FindingSeverity.High, "SQL servers should have vulnerability assessment configured"),
            Assert.Single(recommendations, item => item.Source == RecommendationSource.Defender && item.Severity == FindingSeverity.High));
        Assert.Equal(new AzureRecommendation(Find(snapshot, "asp-northstar-legacy").Id, RecommendationSource.Advisor, "Cost", FindingSeverity.High,
                "App Service plan has no apps", "Delete the plan to stop its charges", 664.32m, "EUR", SavingsPerYear: true),
            Assert.Single(recommendations, item => item.Category == "Cost"));
        // A subscription-wide recommendation whose solution repeats its problem.
        Assert.Equal(new AzureRecommendation($"/subscriptions/{Subscription}", RecommendationSource.Advisor, "OperationalExcellence",
            FindingSeverity.Medium, "Create Azure Service Health alerts"), Assert.Single(recommendations, item => item.Category == "OperationalExcellence"));
        // The shared subscription's assessment is outside this capture.
        Assert.DoesNotContain(recommendations, item => item.ResourceId.Contains("22222222", StringComparison.Ordinal));
        Assert.Equal(recommendations.OrderBy(item => item.Severity).Select(item => item.Severity), recommendations.Select(item => item.Severity));
        Assert.True(snapshot.IsValid());

        var refused = await new AzureCliReplay { RecommendationsAvailable = false }.CaptureAsync(CancellationToken.None);
        Assert.Null(refused.Recommendations);
        Assert.Contains("Microsoft Defender for Cloud recommendations unavailable.", refused.Notices);
        Assert.Contains("Azure Advisor recommendations unavailable.", refused.Notices);
        Assert.Equal(snapshot.Resources, refused.Resources);
    }

    [Fact]
    public async Task Keeps_who_changed_what_for_the_requested_days_without_property_values()
    {
        var now = DateTimeOffset.UtcNow;
        var replay = new AzureCliReplay { Now = now, Options = new() { ChangeDays = 7 } };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        var log = Assert.IsType<ChangeLog>(snapshot.ChangeLog);
        Assert.InRange(log.From, now.AddDays(-7).AddMinutes(-1), now.AddDays(-7).AddMinutes(1));
        // The change from 400 hours ago is too old, and the shared subscription isn't captured.
        Assert.Equal(["asp-northstar-commerce", "sql-northstar-fulfillment", "pe-fulfillment-sql", "legacy-orders-cache", "sb-northstar-orders"],
            log.Records.Reverse().Select(record => ArmId.TryParse(record.ResourceId, out var parsed) ? parsed.Name : ""));
        var resize = log.Records[^1];
        Assert.Equal(Find(snapshot, "asp-northstar-commerce").Id, resize.ResourceId);
        Assert.Equal(("Update", "maria.kowalska@northstar.example", "User", "Azure Portal"),
            (resize.ChangeType, resize.ChangedBy, resize.ChangedByType, resize.ClientType));
        Assert.Equal(["sku.name", "sku.tier"], resize.Properties);
        Assert.True(log.Records[0].BySystem);
        Assert.DoesNotContain("TEST_IGNORED_CHANGE_VALUE", JsonSerializer.Serialize(snapshot, AzureSnapshot.Json), StringComparison.Ordinal);
        Assert.Contains(replay.Requests, request => request.Contains("ago(7d)", StringComparison.Ordinal));
        Assert.True(snapshot.IsValid());

        var unrequested = new AzureCliReplay();
        Assert.Null((await unrequested.CaptureAsync(CancellationToken.None)).ChangeLog);
        Assert.DoesNotContain(unrequested.Requests, request => request.Contains("resourcechanges", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Round_trips_recommendations_and_the_change_log_and_upgrades_a_version_three_capture()
    {
        using var directory = new TemporaryDirectory();
        var snapshot = await new AzureCliReplay { Options = new() { Costs = true, ChangeDays = 7 } }.CaptureAsync(CancellationToken.None);
        var path = Path.Combine(directory.Path, "snapshot.json");
        await SnapshotFile.PublishAsync(path, snapshot, CancellationToken.None);

        var loaded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(snapshot.Recommendations, loaded.Recommendations);
        Assert.Equal(snapshot.ChangeLog!.From, loaded.ChangeLog!.From);
        Assert.Equal(snapshot.ChangeLog.Records.Select(record => (record.ResourceId, record.ChangedBy, string.Join(",", record.Properties))),
            loaded.ChangeLog.Records.Select(record => (record.ResourceId, record.ChangedBy, string.Join(",", record.Properties))));
        // Recommendations and change history are not part of the topology, so they don't archive a capture again.
        Assert.Equal(SnapshotHistory.Fingerprint(snapshot), SnapshotHistory.Fingerprint(snapshot with { Recommendations = null, ChangeLog = null }));

        var previous = JsonSerializer.SerializeToNode(snapshot, AzureSnapshot.Json)!.AsObject();
        previous["version"] = 3;
        previous.Remove("recommendations");
        previous.Remove("changeLog");
        await File.WriteAllTextAsync(path, previous.ToJsonString());

        var upgraded = await SnapshotFile.ReadAsync(path, CancellationToken.None);
        Assert.Equal(AzureSnapshot.CurrentVersion, upgraded.Version);
        Assert.Null(upgraded.Recommendations);
        Assert.Null(upgraded.ChangeLog);
        Assert.Equal(snapshot.Costs!.Resources, upgraded.Costs!.Resources);
    }

    private static TopologyResource Resource(string type, string name) =>
        new($"/subscriptions/{Subscription}/resourceGroups/rg-test/providers/{type}/{name}", name, type, "rg-test", "westeurope", null, null, null);

    private static TopologyResource Child(TopologyResource parent, string collection, string name) =>
        new($"{parent.Id}/{collection}/{name}", name, $"{parent.Type}/{collection}", parent.Group, parent.Location, parent.Id, null, null);

    private static TopologyResource Find(AzureSnapshot snapshot, string name) =>
        Assert.Single(snapshot.Resources, resource => resource.Name == name);
}
