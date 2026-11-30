using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Explorer;
using AzureArchitecture.Visualiser.Components.Pages;
using AzureArchitecture.Visualiser.Services;

namespace AzureArchitecture.Tests;

public sealed class ScaleAndReportTests
{
    private const string Subscription = "11111111-1111-4111-8111-111111111111";

    [Fact]
    public void Fits_a_chart_of_over_a_hundred_cards_wider_than_eight_columns_and_keeps_smaller_charts_as_they_were()
    {
        var (nodes, edges) = Chart(300, 150);

        var fitted = MapLayout.Fit(nodes, edges);
        var eight = new MapLayout(nodes, edges, 8);

        Assert.True(fitted.Columns > 8, $"Expected more than eight columns, found {fitted.Columns}.");
        // The fitted chart shows at a clearly larger scale in a panel twice as wide as it is high.
        Assert.True(Math.Max(fitted.Width / 2.0, fitted.Height) < Math.Max(eight.Width / 2.0, eight.Height) * .75);
        var (small, links) = Chart(60, 30);
        Assert.InRange(MapLayout.Fit(small, links).Columns, 3, 8);
    }

    [Fact]
    public void Limits_a_large_chart_to_its_most_connected_cards_and_keeps_the_selection_and_trace()
    {
        var (index, lonely, plan) = LargeIndex(groups: 20);
        var options = new ExplorerOptions { View = ExplorerView.ResourceMap };

        var limited = new ExplorerModel(index, options, cardLimit: 50);

        Assert.Equal(50, limited.Layout.Cards.Length);
        Assert.Equal(120, limited.TotalCards);
        Assert.True(limited.Limited);
        // Every plan hosts three apps, so the plans come first and unlinked accounts are left off.
        Assert.Equal(20, limited.Layout.Cards.Count(card => card.Node.Resource!.Type == "Microsoft.Web/serverfarms"));
        Assert.DoesNotContain(limited.Layout.Cards, card => card.Node.Resource!.Type == "Microsoft.Storage/storageAccounts");

        // A selected card that was left off is drawn, in place of a less connected one.
        var selected = new ExplorerModel(index, options with { Selection = lonely }, limited, 50);
        Assert.Contains(selected.Layout.Cards, card => card.Node.Key == lonely);
        Assert.Equal(50, selected.Layout.Cards.Length);

        Assert.Equal(120, new ExplorerModel(index, options with { ShowAll = true }, cardLimit: 50).Layout.Cards.Length);
        Assert.False(new ExplorerModel(index, options, cardLimit: 0).Limited);

        // A trace is applied before the limit, which then keeps the nearest cards.
        var trace = options with { Selection = plan, Trace = TraceMode.Impact };
        var traced = new ExplorerModel(index, trace, cardLimit: 50);
        Assert.Equal(4, traced.Layout.Cards.Length);
        Assert.False(traced.Limited);
        var nearest = new ExplorerModel(index, trace, cardLimit: 2);
        Assert.Equal(2, nearest.Layout.Cards.Length);
        Assert.Contains(nearest.Layout.Cards, card => card.Node.Key == plan);
        Assert.Equal(3, nearest.Trace!.Reached.Length);
    }

    [Fact]
    public async Task Builds_a_self_contained_report_with_every_section_and_encoded_values()
    {
        var current = await new AzureCliReplay { Options = new() { Costs = true, ChangeDays = 7 } }.CaptureAsync(CancellationToken.None);
        var hostile = current with
        {
            Resources = [.. current.Resources.Select(resource => resource.Name == "asp-northstar-legacy"
                ? resource with { Name = "<script>alert('plan')</script>" } : resource)]
        };
        var index = new TopologyIndex(MapState.Empty with { Snapshot = hostile }, true, null, SimulationHost.EarlierCapture(hostile));
        var overview = new ExplorerModel(index, new ExplorerOptions()).Layout;

        var html = ReportExport.Html(index, overview, new DateTimeOffset(2026, 11, 30, 9, 15, 0, TimeSpan.Zero));

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:\">", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(&#39;plan&#39;)&lt;/script&gt;", html);
        foreach (var section in new[] { "overview", "security", "resilience", "cleanup", "changes", "history", "notices" })
            Assert.Contains($"<section id=\"{section}\">", html);
        Assert.Contains("<svg", html);
        Assert.Contains("generated 30 Nov 2026, 09:15 UTC", html);
        Assert.Contains("SQL servers should have vulnerability assessment configured", html);
        Assert.Contains("App Service plan without apps", html);
        Assert.Contains("No longer public", html);
        Assert.Contains("maria.kowalska@northstar.example via Azure Portal", html);
        Assert.Contains("and the people and applications that changed them", html);
        // Without analysed documentation there is no drift section.
        Assert.DoesNotContain("<section id=\"drift\">", html);
    }

    [Fact]
    public async Task Badges_public_tag_groups_and_folded_group_cards_and_handles_an_absent_parent()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var endpoint = snapshot.Resources.Single(resource => resource.Name == "northstar-storefront");
        var profile = snapshot.Resources.Single(resource => resource.Id == endpoint.ParentId);
        var group = snapshot.Groups.Single(group => group.Name == profile.Group);
        var index = new TopologyIndex(MapState.Empty with { Snapshot = snapshot }, false, null, null);
        var groupView = new ExplorerModel(index, new ExplorerOptions { Group = group.Key, ExposedOnly = true });

        Assert.False(index.ResourceNode(profile).Exposed);
        Assert.True(Assert.Single(groupView.Layout.Cards, card => card.Node.Key == profile.Id).Node.Exposed);

        var withoutParent = snapshot with
        {
            Resources = [endpoint with { Tags = null }],
            Groups = [group with { Tags = new TagSet([new("workload", "storefront")]) }],
            Connections = []
        };
        Assert.True(withoutParent.IsValid());
        var tags = new TopologyIndex(MapState.Empty with { Snapshot = withoutParent }, false, "workload", null);
        var overview = new ExplorerModel(tags, new ExplorerOptions { ExposedOnly = true });
        var tagCard = Assert.Single(overview.Layout.Cards).Node;
        Assert.Equal("workload: storefront", tagCard.Name);
        Assert.True(tagCard.Exposed);
    }

    [Fact]
    public async Task Traces_a_child_queue_without_including_sibling_queue_consumers()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var queue = snapshot.Resources.Single(resource => resource.Name == "order-intake");
        var sibling = queue with { Id = queue.ParentId + "/queues/another-queue", Name = "another-queue" };
        var first = snapshot.Resources.Single(resource => resource.Name == "order-routing-api");
        var other = snapshot.Resources.Single(resource => resource.Name == "fulfillment-worker");
        Assert.NotNull(queue.ParentId);
        var topology = snapshot with
        {
            Resources = [.. snapshot.Resources, sibling],
            Connections =
            [
                new Connection(first.Id, queue.Id, ConnectionKind.Dependency, "Consumes", EvidenceSource.Azure, "test"),
                new Connection(other.Id, sibling.Id, ConnectionKind.Dependency, "Consumes", EvidenceSource.Azure, "test")
            ]
        };
        var index = new TopologyIndex(MapState.Empty with { Snapshot = topology }, false, null, null);
        var options = new ExplorerOptions { View = ExplorerView.ResourceMap, Selection = queue.Id };

        var active = new ExplorerModel(index, options with { Trace = TraceMode.Impact });

        Assert.Equal(queue.Id, active.Trace!.Root);
        Assert.Equal(first.Id, Assert.Single(active.Trace.Reached).Node.Key);
        Assert.True(new ExplorerModel(index, options).Folded);
    }

    [Fact]
    public async Task Draws_a_removed_baseline_resource_once_when_the_current_capture_references_it()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var baseline = SimulationHost.EarlierCapture(snapshot);
        var removed = baseline.Resources.Single(resource => resource.Name == "legacy-orders-cache");
        var api = snapshot.Resources.Single(resource => resource.Name == "order-routing-api");
        var current = snapshot with
        {
            Resources = [.. snapshot.Resources, removed with { External = true, Sku = null, Settings = null }],
            Connections = [.. snapshot.Connections, new Connection(api.Id, removed.Id, ConnectionKind.Dependency,
                "Cache", EvidenceSource.Azure, "properties.cacheId")]
        };
        var index = new TopologyIndex(MapState.Empty with { Snapshot = current }, false, null, baseline);

        Assert.Equal(removed, index.FindAny(removed.Id));
        Assert.DoesNotContain(index.Resources, resource => resource.Id == removed.Id);
        Assert.Null(index.PortalLink(removed.Id));
        var map = new ExplorerModel(index, new ExplorerOptions { View = ExplorerView.ResourceMap, Selection = removed.Id });
        var group = new ExplorerModel(index, new ExplorerOptions { Group = index.GroupKey(api) });
        Assert.Equal(NodeMark.Removed, map.SelectedNode!.Mark);
        Assert.False(map.SelectedNode.CanOpen);
        Assert.False(map.CanTrace(map.SelectedNode));
        Assert.Equal(NodeMark.Removed, Assert.Single(map.Layout.Cards, card => card.Node.Key == removed.Id).Node.Mark);
        Assert.Equal(NodeMark.Removed, Assert.Single(group.Layout.Cards, card => card.Node.Key == removed.Id).Node.Mark);
        Assert.Contains(map.Layout.Arrows, arrow => !arrow.Edge.Removed && arrow.Edge.From == api.Id && arrow.Edge.To == removed.Id);
    }

    [Fact]
    public async Task Sorts_and_exports_own_costs_with_separate_currency_totals()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var child = snapshot.Resources.Single(resource => resource.Name == "order-intake");
        var parent = snapshot.Resources.Single(resource => resource.Id == child.ParentId);
        var day = new DateOnly(2026, 11, 29);
        var current = snapshot with
        {
            Costs = new CostSummary(day, day,
            [new ResourceCost(parent.Id, 2.25m, "EUR"), new ResourceCost(parent.Id, 1.25m, "USD"), new ResourceCost(child.Id, 20m, "EUR")])
        };
        var index = new TopologyIndex(MapState.Empty with { Snapshot = current }, false, null, null);
        var inventory = new ExplorerModel(index, new ExplorerOptions { View = ExplorerView.Inventory, Sort = InventorySort.Cost });

        Assert.Equal(new[] { child.Id, parent.Id }, inventory.InventoryResources.Take(2).Select(resource => resource.Id));
        var parentRow = Assert.Single(inventory.InventoryRows(), row => row[0] == parent.Name);
        Assert.Equal(new[] { "3.50", "EUR USD" }, parentRow[^2..]);
        Assert.Equal(23.50m, index.CostAmount(parent.Id));
    }

    private static (TopologyIndex Index, string Lonely, string Plan) LargeIndex(int groups)
    {
        var resources = new List<TopologyResource>();
        var links = new List<Connection>();
        var resourceGroups = new List<ResourceGroup>();
        for (var group = 0; group < groups; group++)
        {
            var name = $"rg-{group:00}";
            resourceGroups.Add(new ResourceGroup(name, "westeurope", Subscription));
            TopologyResource Add(string type, string resource)
            {
                var added = new TopologyResource($"/subscriptions/{Subscription}/resourceGroups/{name}/providers/{type}/{resource}",
                    resource, type, name, "westeurope", null, null, null);
                resources.Add(added);
                return added;
            }
            var plan = Add("Microsoft.Web/serverfarms", $"plan-{group:00}");
            for (var app = 0; app < 3; app++)
                links.Add(new Connection(Add("Microsoft.Web/sites", $"app-{group:00}-{app}").Id, plan.Id, ConnectionKind.Dependency,
                    "App Service hosting", EvidenceSource.Azure, "properties.serverFarmId"));
            Add("Microsoft.Storage/storageAccounts", $"st{group:00}a");
            Add("Microsoft.Storage/storageAccounts", $"st{group:00}b");
        }
        var snapshot = new AzureSnapshot(AzureSnapshot.CurrentVersion, DateTimeOffset.UtcNow, [new SubscriptionInfo(Subscription, "Scale")],
            [.. resourceGroups], [.. resources], [.. links], []);
        return (new TopologyIndex(MapState.Empty with { Snapshot = snapshot }, true, null, null),
            resources.Last(resource => resource.Type == "Microsoft.Storage/storageAccounts").Id, resources[0].Id);
    }

    private static (MapNode[] Nodes, MapEdge[] Edges) Chart(int count, int links)
    {
        var nodes = Enumerable.Range(0, count).Select(index => new MapNode($"n{index}", $"node {index}", "Service", "resource", "Group", "")).ToArray();
        var edges = Enumerable.Range(0, links).Select(index => new MapEdge($"n{index * 2}", $"n{(index * 2 + 1) % count}",
            [new Connection($"n{index * 2}", $"n{(index * 2 + 1) % count}", ConnectionKind.Dependency, "Uses", EvidenceSource.Azure, "test")])).ToArray();
        return (nodes, edges);
    }
}
