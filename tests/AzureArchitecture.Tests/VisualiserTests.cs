using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace AzureArchitecture.Tests;

public sealed class BrowserFixture : IAsyncLifetime
{
    private IPlaywright? playwright;
    internal SimulationHost Host { get; private set; } = null!;
    internal IBrowser Browser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Host = await SimulationHost.StartAsync(0, timeout.Token);
        playwright = await Playwright.CreateAsync();
        Browser = await playwright.Chromium.LaunchAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (Browser is not null)
                await Browser.DisposeAsync();
        }
        finally
        {
            playwright?.Dispose();
            if (Host is not null)
                await Host.DisposeAsync();
        }
    }
}

public sealed class VisualiserTests(BrowserFixture fixture) : IClassFixture<BrowserFixture>, IAsyncLifetime
{
    private readonly ConcurrentQueue<string> pageErrors = new();
    private IBrowserContext context = null!;
    private IPage page = null!;
    private SimulationHost? isolatedHost;

    private ILocator Chart => page.GetByRole(AriaRole.Region, new() { Name = "Directed relationship chart" });
    private ILocator Inspector => page.GetByRole(AriaRole.Complementary, new() { Name = "Inspector" });
    private ILocator Sidebar => page.GetByRole(AriaRole.Complementary, new() { Name = "Resource group navigation" });
    private ILocator Search => page.GetByRole(AriaRole.Searchbox, new() { Name = "Find resources or groups" });

    public async Task InitializeAsync()
    {
        context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1600, Height = 1000 } });
        page = await context.NewPageAsync();
        page.SetDefaultTimeout(8_000);
        page.PageError += (_, error) => pageErrors.Enqueue(error);
        await NavigateAsync(fixture.Host.Address);
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (context is not null)
                await context.DisposeAsync();
        }
        finally
        {
            if (isolatedHost is not null)
                await isolatedHost.DisposeAsync();
        }
        Assert.Empty(pageErrors);
    }

    [Fact]
    public async Task Overview_shows_both_sources_and_uses_group_names_for_directed_relationships()
    {
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Azure topology", Exact = true })).ToBeVisibleAsync();
        var metrics = page.Locator(".metrics");
        await Expect(metrics.Locator(".metric").Filter(new() { HasText = "Relationships" })).ToContainTextAsync("43");
        await Expect(metrics.Locator(".metric").Filter(new() { HasText = "Source documents" })).ToContainTextAsync("3");
        await Expect(Node("rg-northstar-messaging")).ToBeVisibleAsync();
        await Expect(Node("Warsaw Fulfillment Systems")).ToContainTextAsync("on-premises Warsaw DC");
        await Expect(Node("Lodz Factory Systems")).ToBeVisibleAsync();
        await Expect(Node("Katowice ERP Systems")).ToBeVisibleAsync();
        await Expect(Node("Continuity Operations")).ToBeVisibleAsync();
        await Expect(Node("External systems")).ToBeVisibleAsync();
        await Expect(Node("rg-northstar-future")).ToHaveCountAsync(0);
        await Expect(Edge("Documented flow", "rg-northstar-messaging", "Warsaw Fulfillment Systems")).ToHaveTextAsync("Fulfillment commands");
        await Expect(Edge("Documented flow", "Warsaw Fulfillment Systems", "rg-northstar-messaging")).ToHaveTextAsync("Inventory deltas");

        await Node("Warsaw Fulfillment Systems").ClickAsync();
        await Expect(Inspector.Locator(".inspection")).ToContainTextAsync("The Warsaw Fulfillment Systems group runs in the on-premises Warsaw DC.");
        await page.GetByText("1 Azure collection notice(s)", new() { Exact = true }).ClickAsync();
        await Expect(page.GetByText("Azure collection elasticPools unavailable for sql-northstar-fulfillment (Microsoft.Sql/servers).",
            new() { Exact = true })).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Zoom in", Exact = true }).ClickAsync();
        await Expect(Chart.Locator(".graph-layer")).ToHaveAttributeAsync("style", new Regex(@"scale\(1\.15\)"));
        await page.GetByRole(AriaRole.Button, new() { Name = "Reset zoom", Exact = true }).ClickAsync();
        await Expect(Chart.Locator(".graph-layer")).ToHaveAttributeAsync("style", new Regex(@"scale\(1\)"));
    }

    [Fact]
    public async Task Resource_map_draws_arrowheads_at_the_correct_targets_and_places_all_cards_inside_the_canvas()
    {
        await ShowResourceMapAsync();
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(67);
        await Expect(Chart.Locator("path.edge")).ToHaveCountAsync(43);
        await Expect(Edge("Configured data path", "appi-order-routing", "law-northstar-operations"))
            .ToHaveTextAsync("Application telemetry → Log Analytics");
        await Expect(Edge("Azure dependency", "order-routing-api", "asp-northstar-commerce")).ToHaveTextAsync("App Service hosting");
        await Expect(Edge("ARM reference", "order-routing-origin", "order-routing-api")).ToHaveTextAsync("ARM resource reference");
        await Expect(Edge("Documented flow", "fulfillment-worker", "fulfillment-db")).ToHaveTextAsync("Committed fulfillment records");

        Assert.True(await Chart.EvaluateAsync<bool>("""
            chart => {
              const svg = chart.querySelector('svg.graph-edges');
              const paths = [...svg.querySelectorAll('path.edge')];
              const layer = chart.querySelector('.graph-layer').getBoundingClientRect();
              const boxes = [...chart.querySelectorAll('.map-node')].map(node => node.getBoundingClientRect());
              return paths.length === chart.querySelectorAll('.edge-label').length &&
                paths.every(path => {
                  const marker = path.getAttribute('marker-end').match(/^url\(#(.+)\)$/);
                  return marker && svg.querySelector(`#${marker[1]}`) && path.getTotalLength() > 0;
                }) && boxes.every((box, index) =>
                  box.left >= layer.left && box.top >= layer.top && box.right <= layer.right && box.bottom <= layer.bottom &&
                  boxes.slice(index + 1).every(other => box.right <= other.left || other.right <= box.left ||
                    box.bottom <= other.top || other.bottom <= box.top));
            }
            """), "Every relationship must have a marked path and every card must fit without overlapping another card.");

        var path = Chart.Locator("path.edge.documented").Filter(new() { HasText = "Committed fulfillment records" });
        await Expect(path).ToHaveCountAsync(1);
        Assert.True(await path.EvaluateAsync<bool>("""
            path => {
              const chart = path.closest('.graph-layer');
              const canvas = path.ownerSVGElement.getBoundingClientRect();
              const card = name => chart.querySelector(`button[title="${name}"]`).closest('.map-node').getBoundingClientRect();
              const source = card('fulfillment-worker');
              const target = card('fulfillment-db');
              const start = path.getPointAtLength(0);
              const end = path.getPointAtLength(path.getTotalLength());
              return start.x + canvas.left > source.left && start.x + canvas.left < source.right &&
                Math.abs(start.y + canvas.top - source.bottom) <= 2 &&
                end.x + canvas.left > target.left && end.x + canvas.left < target.right &&
                Math.min(Math.abs(end.y + canvas.top - target.top), Math.abs(end.y + canvas.top - target.bottom)) <= 7;
            }
            """), "The documented arrow must start on the worker and end at the database card.");
    }

    [Fact]
    public async Task On_premises_group_shows_bidirectional_flows_and_verbatim_evidence_with_endpoint_navigation()
    {
        await OpenNodeAsync("Warsaw Fulfillment Systems");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Warsaw Fulfillment Systems", Exact = true, Level = 1 })).ToBeVisibleAsync();
        await Expect(Node("Scanner Broker")).ToBeVisibleAsync();
        await Expect(Edge("Documented flow", "warehouse-dispatch", "Warehouse Bridge")).ToHaveTextAsync("Fulfillment commands");
        await Expect(Edge("Documented flow", "Warehouse Bridge", "stock-adjustments")).ToHaveTextAsync("Inventory deltas");
        await Node("Warehouse Bridge").ClickAsync();
        await Expect(Inspector.Locator(".inspection")).ToContainTextAsync("Documentation (external)");
        await Expect(Inspector.Locator(".inspection")).ToContainTextAsync("Warehouse Bridge is the Service Bus integration service in Warsaw Fulfillment Systems.");

        var delivery = Inspector.Locator("details.relation").Filter(new() { HasText = "Fulfillment commands" });
        await delivery.Locator("summary").ClickAsync();
        await Expect(delivery.Locator(".relation-direction")).ToHaveTextAsync(new Regex(@"warehouse-dispatch\s*Warehouse Bridge"));
        await Expect(delivery.GetByText(Path.Combine("on-premises", "warehouse-and-factory.md"), new() { Exact = true })).ToBeVisibleAsync();
        await Expect(delivery.GetByText("The warehouse-dispatch subscription delivers fulfillment commands to Warehouse Bridge.",
            new() { Exact = true })).ToBeVisibleAsync();
        await delivery.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "warehouse-dispatch", Exact = true, Level = 1 })).ToBeVisibleAsync();
        await Expect(Inspector.GetByRole(AriaRole.Button, new() { Name = "order-events", Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Filters_dependencies_and_references_without_hiding_documented_flows_then_toggles_sources()
    {
        await ShowResourceMapAsync();
        var vpn = Edge("Documented dependency", "Warehouse Bridge", "vgw-northstar-hub");
        var flow = Edge("Documented flow", "Warehouse Bridge", "stock-adjustments");
        await Expect(vpn).ToHaveTextAsync("Hybrid VPN route");
        await Expect(flow).ToBeVisibleAsync();

        var flowOnly = page.GetByRole(AriaRole.Checkbox, new() { Name = "Data flow only" });
        await flowOnly.CheckAsync();
        await Expect(vpn).ToHaveCountAsync(0);
        await Expect(Chart.Locator(".edge.dependency, .edge.reference")).ToHaveCountAsync(0);
        await Expect(flow).ToBeVisibleAsync();
        await Expect(Edge("Configured data path", "pe-fulfillment-sql", "sql-northstar-fulfillment")).ToHaveTextAsync("Private Link");

        await OpenNodeAsync("Warehouse Bridge");
        await page.GetByRole(AriaRole.Button, new() { Name = "Azure only", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Azure topology", Exact = true })).ToBeVisibleAsync();
        await ShowResourceMapAsync();
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(58);
        await Expect(Node("Warehouse Bridge")).ToHaveCountAsync(0);
        await Expect(Node("shared-transit-vnet")).ToContainTextAsync("Referenced");
        await Expect(Chart.Locator(".edge.documented")).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Button, new() { Name = "Azure + documentation", Exact = true }).ClickAsync();
        await flowOnly.UncheckAsync();
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(67);
        await Expect(Node("shared-transit-vnet")).ToContainTextAsync("Documented external");
        await Expect(vpn).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Drills_through_service_bus_children_including_the_second_azure_page()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "rg-northstar-messaging" }).ClickAsync();
        await Expect(Node("sb-northstar-orders")).ToContainTextAsync("4 children");
        await Expect(Node("order-returns")).ToHaveCountAsync(0);
        await OpenNodeAsync("sb-northstar-orders");
        await Expect(Node("order-events")).ToBeVisibleAsync();
        await Expect(Node("order-returns")).ToContainTextAsync("1 child");
        await Expect(Node("returns-reconciliation")).ToHaveCountAsync(0);
        await OpenNodeAsync("order-returns");
        await Expect(Node("returns-reconciliation")).ToBeVisibleAsync();
        await OpenNodeAsync("returns-reconciliation");
        await Expect(Inspector.Locator(".facts")).ToContainTextAsync("Microsoft.ServiceBus/namespaces/topics/subscriptions");
        await Inspector.GetByRole(AriaRole.Button, new() { Name = "order-returns", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "order-returns", Exact = true, Level = 1 })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Subscription_scope_and_inventory_search_show_azure_and_documented_sources_correctly()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Subscription scope" }).ClickAsync();
        await Expect(Node("northstar-monthly")).ToBeVisibleAsync();
        await Expect(Node("require-private-data")).ToBeVisibleAsync();
        await Expect(Edge("Configured data path", "export-subscription-activity", "group-audit-law")).ToHaveTextAsync("Diagnostic logs → Log Analytics");
        await Node("export-subscription-activity").ClickAsync();
        var diagnostics = Inspector.Locator("details.relation").Filter(new() { HasText = "Diagnostic logs → Log Analytics" });
        await diagnostics.Locator("summary").ClickAsync();
        await Expect(diagnostics.GetByText("properties.workspaceId", new() { Exact = true })).ToBeVisibleAsync();

        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "All resources" }).ClickAsync();
        await Search.FillAsync("  DISPATCH-EVIDENCE  ");
        var rows = page.Locator(".inventory-table tbody tr");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows).ToContainTextAsync("Azure inventory");
        await Expect(rows).ToContainTextAsync("Microsoft.Storage/storageAccounts/blobServices/containers");
        await Search.FillAsync("parcel notify");
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows).ToContainTextAsync("Documentation (external)");
        await Expect(rows).ToContainTextAsync("External systems");
        await Search.FillAsync("a system missing from the fixture");
        await Expect(rows).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Refresh_azure_and_analyse_documents_work_independently_from_an_empty_start()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = await NavigateToIsolatedHostAsync(timeout.Token, includeSnapshot: false, autoAnalyse: false);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Waiting for the first snapshot", Exact = true })).ToBeVisibleAsync();
        var analyse = page.GetByRole(AriaRole.Button, new() { Name = "Analyse documents", Exact = true });
        await analyse.ClickAsync();
        await Expect(Node("Warsaw Fulfillment Systems")).ToBeVisibleAsync();
        await Expect(Node("rg-northstar-messaging")).ToHaveCountAsync(0);
        await Expect(page.GetByText("Waiting for the collector to publish a snapshot.", new() { Exact = true })).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Refresh Azure", Exact = true }).ClickAsync();
        await Expect(Node("rg-northstar-messaging")).ToBeVisibleAsync();
        await Expect(Node("Warsaw Fulfillment Systems")).ToHaveCountAsync(0);
        await analyse.ClickAsync();
        await Expect(Edge("Documented flow", "rg-northstar-messaging", "Warsaw Fulfillment Systems")).ToHaveTextAsync("Fulfillment commands");
        Assert.Equal(19, host.RefreshService.Current.Documentation.Links.Length);
        Assert.True(File.Exists(host.RefreshService.SnapshotPath));
    }

    [Fact]
    public async Task Keeps_the_last_good_chart_when_a_snapshot_is_invalid_and_recovers_on_the_next_publish()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = await NavigateToIsolatedHostAsync(timeout.Token);
        var snapshot = host.RefreshService.Current.Snapshot!;
        var bad = snapshot with { Connections = [.. snapshot.Connections, snapshot.Connections[0] with { To = "unresolved" }] };
        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, bad, timeout.Token);

        await Expect(page.GetByText("Showing last capture", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("The snapshot could not be read. Check its schema and file permissions.", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Node("rg-northstar-commerce")).ToBeVisibleAsync();
        await Expect(Node("Continuity Operations")).ToBeVisibleAsync();

        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, snapshot with { Subscription = "Northstar recovered capture" }, timeout.Token);
        await Expect(page.GetByText("Northstar recovered capture", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Watching snapshot", new() { Exact = true })).ToBeVisibleAsync();
    }

    private async Task NavigateAsync(string address)
    {
        var response = await page.GotoAsync(address);
        Assert.Equal(200, response?.Status);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Azure topology", Exact = true })).ToBeVisibleAsync();
    }

    private async Task<SimulationHost> NavigateToIsolatedHostAsync(CancellationToken cancellationToken,
        bool includeSnapshot = true, bool autoAnalyse = true)
    {
        isolatedHost = await SimulationHost.StartAsync(0, cancellationToken, includeSnapshot, autoAnalyse);
        await NavigateAsync(isolatedHost.Address);
        return isolatedHost;
    }

    private ILocator Node(string name) => Chart.GetByTitle(name, new() { Exact = true });

    private ILocator Edge(string kind, string from, string to) =>
        Chart.GetByRole(AriaRole.Group, new() { Name = $"{kind} from {from} to {to}", Exact = true });

    private Task ShowResourceMapAsync() => Sidebar.GetByRole(AriaRole.Button, new() { Name = "Resource map", Exact = true }).ClickAsync();

    private Task OpenNodeAsync(string name) => Chart.GetByRole(AriaRole.Button, new() { Name = $"Open {name}", Exact = true }).ClickAsync();
}
