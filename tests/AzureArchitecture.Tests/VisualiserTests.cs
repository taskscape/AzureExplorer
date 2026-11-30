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
        await Expect(metrics.Locator(".metric").Filter(new() { HasText = "Relationships" })).ToContainTextAsync("49");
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
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "Child resources" }).CheckAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]children=true"));
        // Role and policy assignments, their definitions, the budget and the diagnostic setting are hidden at first.
        await Expect(page.GetByText("Role and policy assignments, budgets and diagnostic settings are hidden.", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(63);
        await Expect(Node("require-private-data")).ToHaveCountAsync(0);
        await Expect(Chart.Locator("path.edge")).ToHaveCountAsync(41);
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "Governance" }).CheckAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]gov=true"));
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(69);
        await Expect(Node("require-private-data")).ToBeVisibleAsync();
        // Generic ARM references are hidden until requested.
        await Expect(Chart.Locator("path.edge")).ToHaveCountAsync(45);
        var reference = Edge("ARM reference", "order-routing-origin", "order-routing-api");
        await Expect(reference).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "ARM references" }).CheckAsync();
        await Expect(Chart.Locator("path.edge")).ToHaveCountAsync(49);
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]refs=true"));
        // The nightly export runs outside Azure, so its calls are drawn from the Application Insights resource it reports to.
        await Expect(Edge("Observed calls", "appi-order-routing", "fulfillment-db")).ToHaveCountAsync(1);
        await Expect(Edge("Configured data path", "appi-order-routing", "law-northstar-operations"))
            .ToHaveTextAsync("Application telemetry → Log Analytics");
        await Expect(Edge("Azure dependency", "order-routing-api", "asp-northstar-commerce")).ToHaveTextAsync("App Service hosting");
        await Expect(Edge("Managed identity access", "id-northstar-commerce", "stnorthstarevidence")).ToHaveTextAsync("Storage Blob Data Contributor");
        await Expect(Edge("Managed identity access", "fulfillment-worker", "sb-northstar-orders")).ToHaveTextAsync("Azure Service Bus Data Receiver");
        // Calls Application Insights observed are drawn with their count, and the inspector names where they come from.
        await Expect(Edge("Observed calls", "fulfillment-worker", "fulfillment-db")).ToContainTextAsync("SQL calls · 96");
        await Expect(page.Locator(".legend")).ToContainTextAsync("Observed calls");
        await Node("fulfillment-worker").ClickAsync();
        var relation = Inspector.Locator("details.relation").Filter(new() { HasText = "SQL calls" });
        await relation.Locator("summary").ClickAsync();
        await Expect(relation).ToContainTextAsync("Application Insights, 7 days to");
        await Expect(relation).ToContainTextAsync("3 failed");
        await Expect(reference).ToHaveTextAsync("ARM resource reference");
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
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "Child resources" }).CheckAsync();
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
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(54);
        await Expect(Node("Warehouse Bridge")).ToHaveCountAsync(0);
        await Expect(Node("shared-transit-vnet")).ToContainTextAsync("Referenced");
        await Expect(Chart.Locator(".edge.documented")).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Button, new() { Name = "Azure + documentation", Exact = true }).ClickAsync();
        await flowOnly.UncheckAsync();
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(63);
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

        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, snapshot with { Subscriptions = [snapshot.Subscriptions[0] with { Name = "Northstar recovered capture" }] }, timeout.Token);
        await Expect(page.GetByText("Northstar recovered capture", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Watching snapshot", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Addresses_restore_the_view_and_back_returns_to_the_previous_one()
    {
        var worker = Resource("fulfillment-worker");
        await page.GotoAsync($"{fixture.Host.Address}/?resource={Uri.EscapeDataString(worker.Id)}&select={Uri.EscapeDataString(worker.Id)}");
        var heading = page.GetByRole(AriaRole.Heading, new() { Name = "fulfillment-worker", Exact = true, Level = 1 });
        await Expect(heading).ToBeVisibleAsync();
        await Expect(Inspector.Locator(".inspection h3")).ToHaveTextAsync("fulfillment-worker");

        await ShowResourceMapAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]view=map"));
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Resource map", Exact = true })).ToBeVisibleAsync();
        await page.GoBackAsync();
        await Expect(heading).ToBeVisibleAsync();

        await ShowResourceMapAsync();
        await Search.FillAsync("dispatch");
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]q=dispatch"));
        await page.ReloadAsync();
        await Expect(Search).ToHaveValueAsync("dispatch");
        await Expect(Node("dispatch-evidence")).ToBeVisibleAsync();
        await Expect(Node("order-routing-api")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Inspector_shows_allowed_tags_and_opens_resources_in_the_azure_portal_of_the_owning_directory()
    {
        await ShowResourceMapAsync();
        await Node("order-routing-api").ClickAsync();
        var facts = Inspector.Locator(".facts");
        await Expect(facts).ToContainTextAsync("application");
        await Expect(facts).ToContainTextAsync("production");
        await Expect(facts).Not.ToContainTextAsync("owner");
        var portal = Inspector.GetByRole(AriaRole.Link, new() { Name = "Open in Azure portal" });
        await Expect(portal).ToHaveAttributeAsync("href",
            "https://portal.azure.com/#@77777777-7777-4777-8777-777777777777/resource" + Resource("order-routing-api").Id);
        await Expect(portal).ToHaveAttributeAsync("rel", "noopener noreferrer");

        await Node("Warehouse Bridge").ClickAsync();
        await Expect(Inspector.Locator(".inspection h3")).ToHaveTextAsync("Warehouse Bridge");
        await Expect(portal).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Groups_resources_by_a_tag_using_their_own_parent_or_resource_group_value()
    {
        await page.GetByRole(AriaRole.Combobox, new() { Name = "Group by" }).SelectOptionAsync("application");
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]by=application"));
        await Expect(Node("application: orders")).ToBeVisibleAsync();
        await Expect(Node("application: fulfillment")).ToBeVisibleAsync();
        await Expect(Node("No application tag")).ToBeVisibleAsync();
        await Expect(Node("Warsaw Fulfillment Systems")).ToBeVisibleAsync();

        await OpenNodeAsync("application: orders");
        await Expect(Node("order-routing-api")).ToBeVisibleAsync();
        await Expect(Node("sb-northstar-orders")).ToContainTextAsync("4 children");
        // The worker belongs to another tag group and appears as a peer through its access to the namespace.
        await Expect(Node("fulfillment-worker")).ToContainTextAsync("application: fulfillment");
        await Expect(Edge("Managed identity access", "fulfillment-worker", "sb-northstar-orders")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Compares_with_an_earlier_capture_and_marks_new_resources_on_the_map()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var host = await NavigateToIsolatedHostAsync(timeout.Token);
        var changes = Sidebar.GetByRole(AriaRole.Button, new() { Name = "Changes" });
        await Expect(changes).ToContainTextAsync("1");
        var before = host.RefreshService.Current.Snapshot!;
        var plan = before.Resources.Single(resource => resource.Name == "asp-northstar-commerce");
        var api = before.Resources.Single(resource => resource.Name == "order-routing-api");
        var cache = new TopologyResource(plan.Id.Replace("Microsoft.Web/serverfarms/asp-northstar-commerce", "Microsoft.Cache/redis/orders-cache"),
            "orders-cache", "Microsoft.Cache/redis", plan.Group, "westeurope", null, null, "Standard");
        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, before with
        {
            CapturedAt = before.CapturedAt.AddMinutes(5),
            Resources = [.. before.Resources.Select(resource => resource.Id == plan.Id ? resource with { Sku = "P2v3" } : resource), cache],
            Connections = [.. before.Connections, new Connection(api.Id, cache.Id, ConnectionKind.Dependency, "Session cache", EvidenceSource.Azure,
                "properties.cache")]
        }, timeout.Token);

        await Expect(changes).ToContainTextAsync("2");
        await changes.ClickAsync();
        var summary = page.GetByLabel("Change summary");
        await Expect(summary).ToContainTextAsync("1 added");
        await Expect(summary).ToContainTextAsync("0 removed");
        await Expect(summary).ToContainTextAsync("1 changed");
        await Expect(summary).ToContainTextAsync("1 new link(s)");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Changed resources" })).ToContainTextAsync("SKU P1v3 → P2v3");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "New relationships" })).ToContainTextAsync("order-routing-api → orders-cache");

        await page.GetByRole(AriaRole.Table, new() { Name = "Added resources" }).GetByRole(AriaRole.Button, new() { Name = "orders-cache" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "orders-cache", Exact = true, Level = 1 })).ToBeVisibleAsync();
        await Expect(Node("orders-cache")).ToContainTextAsync("New");
        await Expect(Chart.Locator(".map-node.added")).ToHaveCountAsync(1);
        await Expect(Edge("Azure dependency", "order-routing-api", "orders-cache")).ToHaveTextAsync("Session cache");
    }

    [Fact]
    public async Task Exports_the_chart_as_svg_mermaid_and_drawio_and_the_inventory_as_csv()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "rg-northstar-messaging" }).ClickAsync();
        await Expect(Node("sb-northstar-orders")).ToBeVisibleAsync();
        var files = new Dictionary<string, (string Name, string Text)>();
        foreach (var format in new[] { "SVG image", "Mermaid", "draw.io" })
        {
            await page.Locator(".export-menu summary").ClickAsync();
            var download = await page.RunAndWaitForDownloadAsync(() =>
                page.GetByRole(AriaRole.Button, new() { Name = format, Exact = true }).ClickAsync());
            files[format] = (download.SuggestedFilename, await File.ReadAllTextAsync((await download.PathAsync())!));
        }

        Assert.Equal("azure-topology-rg-northstar-messaging.svg", files["SVG image"].Name);
        Assert.Equal("svg", System.Xml.Linq.XDocument.Parse(files["SVG image"].Text).Root!.Name.LocalName);
        Assert.Contains("sb-northstar-orders", files["SVG image"].Text);
        Assert.Equal("azure-topology-rg-northstar-messaging.mmd", files["Mermaid"].Name);
        Assert.StartsWith("flowchart TD", files["Mermaid"].Text);
        Assert.Contains(System.Xml.Linq.XDocument.Parse(files["draw.io"].Text).Descendants("mxCell"),
            cell => (string?)cell.Attribute("edge") == "1");

        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "All resources" }).ClickAsync();
        var csv = await page.RunAndWaitForDownloadAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Export CSV" }).ClickAsync());
        var text = await File.ReadAllTextAsync((await csv.PathAsync())!);
        Assert.StartsWith("Name,Type,Group,Location,Subscription,Source,Tags,ID,Exposure,Zone resilience,Dependents,Cost,Currency\r\n", text);
        Assert.Contains("order-routing-api,Microsoft.Web/sites,rg-northstar-commerce,westeurope,Northstar Distribution | Simulated Azure,Azure inventory,", text);
    }

    [Fact]
    public async Task Traces_impact_dependencies_and_group_neighbourhoods_from_the_inspector()
    {
        await ShowResourceMapAsync();
        await Expect(page.GetByText("Child resources are shown inside their parents.", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(Node("order-events")).ToHaveCountAsync(0);
        await Node("sb-northstar-orders").ClickAsync();
        var trace = Inspector.GetByRole(AriaRole.Group, new() { Name = "Trace direction" });
        await trace.GetByRole(AriaRole.Button, new() { Name = "Impact", Exact = true }).ClickAsync();

        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]trace=impact"));
        await Expect(Chart.Locator(".map-node.trace-root")).ToContainTextAsync("sb-northstar-orders");
        await Expect(Node("fulfillment-worker")).ToBeVisibleAsync();
        await Expect(Node("Warehouse Bridge")).ToBeVisibleAsync();
        // The API that sends orders can't deliver them while the namespace is down.
        await Expect(Node("order-routing-api")).ToBeVisibleAsync();
        // The App Service plan hosts an app that uses the namespace, but nothing about the plan depends on it.
        await Expect(Node("asp-northstar-commerce")).ToHaveCountAsync(0);
        await Expect(Inspector).ToContainTextAsync("rely on it: they depend on it, send it data or receive its data");

        await Inspector.GetByRole(AriaRole.Combobox, new() { Name = "Trace depth" }).SelectOptionAsync("1");
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]depth=1"));
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(4);
        await trace.GetByRole(AriaRole.Button, new() { Name = "Dependencies", Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]trace=dependencies"));
        await Expect(Node("order-routing-api")).ToBeVisibleAsync();
        await Inspector.GetByRole(AriaRole.Button, new() { Name = "Clear trace" }).ClickAsync();
        await Expect(page).Not.ToHaveURLAsync(new Regex(@"[?&]trace="));
        await Expect(Chart.Locator(".map-node.trace-root")).ToHaveCountAsync(0);

        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Overview" }).ClickAsync();
        await Node("rg-northstar-messaging").ClickAsync();
        await trace.GetByRole(AriaRole.Button, new() { Name = "Neighbourhood", Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]trace=near"));
        await Expect(Chart.Locator(".map-node.trace-root")).ToContainTextAsync("rg-northstar-messaging");
        await Expect(Node("Warsaw Fulfillment Systems")).ToBeVisibleAsync();
        await Expect(Node("rg-northstar-monitoring")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Security_review_lists_findings_and_marks_internet_reachable_resources()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Security" }).ClickAsync();
        await Expect(page.GetByLabel("Exposure summary")).ToContainTextAsync("3 public");
        var findings = page.GetByRole(AriaRole.Table, new() { Name = "Security findings" });
        await Expect(findings.Locator("tr").Filter(new() { HasText = "Allows TLS below 1.2" })).ToContainTextAsync("eh-northstar-telemetry");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Reachable resources" })).ToContainTextAsync("limited by firewall rules");
        var defender = page.GetByRole(AriaRole.Table, new() { Name = "Azure security recommendations" });
        await Expect(defender.Locator("tr").Filter(new() { HasText = "vulnerability assessment" })).ToContainTextAsync("sql-northstar-fulfillment");
        await Expect(defender).Not.ToContainTextAsync("shared-transit-vnet");

        await findings.GetByRole(AriaRole.Button, new() { Name = "order-routing-api" }).First.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "order-routing-api", Exact = true, Level = 1 })).ToBeVisibleAsync();
        var security = Inspector.GetByLabel("Security");
        await Expect(security).ToContainTextAsync("Public network access is enabled for all networks");
        await Expect(security).ToContainTextAsync("HTTPS only");

        await ShowResourceMapAsync();
        await page.GetByRole(AriaRole.Checkbox, new() { Name = "Public only" }).CheckAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]exposed=true"));
        // The Front Door profile is kept because its endpoint, folded inside it, is public.
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(3);
        await Expect(Chart.Locator(".map-node:not(.exposed)")).ToHaveCountAsync(0);
        await Expect(Node("afd-northstar-commerce")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Documentation_drift_compares_documented_links_with_the_azure_configuration()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Documentation drift" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Documentation drift", Exact = true })).ToBeVisibleAsync();
        var summary = page.GetByLabel("Drift summary");
        // Application Insights confirms the three application-level calls that Azure configuration can't show.
        await Expect(summary).ToContainTextAsync("5 confirmed by Azure");
        await Expect(summary).ToContainTextAsync("1 without Azure evidence");
        var unconfirmed = page.GetByRole(AriaRole.Table, new() { Name = "Documented without Azure evidence" });
        await Expect(unconfirmed.Locator("tr").Filter(new() { HasText = "Standby warehouse route" }))
            .ToContainTextAsync("vgw-northstar-hub → shared-transit-vnet");
        await page.GetByText("documented relationship(s) confirmed by Azure").ClickAsync();
        var confirmed = page.GetByRole(AriaRole.Table, new() { Name = "Confirmed relationships" });
        await Expect(confirmed.Locator("tr").Filter(new() { HasText = "Validated orders" })).ToContainTextAsync("Observed calls: Azure Service Bus calls");
        await Expect(confirmed.Locator("tr").Filter(new() { HasText = "Committed fulfillment records" })).ToContainTextAsync("Observed calls: SQL calls");
        var unmentioned = page.GetByRole(AriaRole.Table, new() { Name = "Resources not mentioned in the documentation" });
        await Expect(unmentioned).ToContainTextAsync("asp-northstar-commerce");
        await Expect(unmentioned).Not.ToContainTextAsync("order-routing-api");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Undocumented Azure relationships" })).ToContainTextAsync("Private Link");
    }

    [Fact]
    public async Task Inventory_sorts_and_filters_by_column_and_shows_exposure_and_cost()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "All resources" }).ClickAsync();
        var rows = page.Locator(".inventory-table tbody tr");
        await Expect(page.Locator(".metrics")).ToContainTextAsync("583");

        await page.Locator(".inventory-table th").GetByRole(AriaRole.Button, new() { Name = "Cost" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]sort=cost"));
        await Expect(rows.First).ToContainTextAsync("sql-northstar-fulfillment");
        await Expect(rows.First).ToContainTextAsync("310");
        await Expect(page.Locator(".inventory-table th[aria-sort='descending']")).ToContainTextAsync("Cost ↓");

        await page.GetByRole(AriaRole.Combobox, new() { Name = "Filter by type" }).SelectOptionAsync("Microsoft.Web/sites");
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]type=Microsoft.Web%2Fsites"));
        await Expect(rows).ToHaveCountAsync(1);
        await Expect(rows).ToContainTextAsync("order-routing-api");
        await Expect(rows).ToContainTextAsync("Public");
        await Expect(page.Locator(".inventory-count")).ToContainTextAsync("1 of 69");

        await page.Locator(".inventory-table th").GetByRole(AriaRole.Button, new() { Name = "Dependents" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]sort=dependents"));
        await Expect(page.Locator(".inventory-table th[aria-sort='descending']")).ToContainTextAsync("Dependents ↓");
        await page.Locator(".inventory-table th").GetByRole(AriaRole.Button, new() { Name = "Exposure" }).ClickAsync();
        await Expect(page.Locator(".inventory-table th[aria-sort='descending']")).ToContainTextAsync("Exposure ↓");
        await page.Locator(".inventory-table th").GetByRole(AriaRole.Button, new() { Name = "Exposure" }).ClickAsync();
        await Expect(page.Locator(".inventory-table th[aria-sort='ascending']")).ToContainTextAsync("Exposure ↑");
    }

    [Fact]
    public async Task Limits_a_chart_to_its_most_connected_cards_until_asked_to_show_all()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await NavigateToIsolatedHostAsync(timeout.Token, arguments: ["--Architecture:MapCardLimit", "20"]);
        await ShowResourceMapAsync();
        var note = page.Locator(".limit-hint");
        await Expect(note).ToContainTextAsync("Showing the 20 most connected of");
        await Expect(Chart.Locator(".map-node")).ToHaveCountAsync(20);

        await note.GetByRole(AriaRole.Button, new() { Name = "Show all" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]all=true"));
        await Expect(note).ToContainTextAsync("Showing all");
        Assert.True(await Chart.Locator(".map-node").CountAsync() > 20);

        // A trace is drawn whole when it fits, and opening another view returns to the limit.
        await Node("sb-northstar-orders").ClickAsync();
        await Inspector.GetByRole(AriaRole.Group, new() { Name = "Trace direction" }).GetByRole(AriaRole.Button, new() { Name = "Impact", Exact = true }).ClickAsync();
        await Expect(page).Not.ToHaveURLAsync(new Regex(@"[?&]all="));
        await Expect(Chart.Locator(".map-node.trace-root")).ToContainTextAsync("sb-northstar-orders");
        await Expect(note).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Downloads_a_single_file_report_that_opens_without_the_visualiser()
    {
        var download = await page.RunAndWaitForDownloadAsync(() =>
            page.GetByRole(AriaRole.Button, new() { Name = "Download report" }).ClickAsync());

        Assert.Matches(@"^azure-topology-report-northstar-distribution-simulated-azure-\d{8}-\d{4}\.html$", download.SuggestedFilename);
        var html = await File.ReadAllTextAsync((await download.PathAsync())!);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        var report = await context.NewPageAsync();
        await report.SetContentAsync(html);
        foreach (var heading in new[] { "Overview", "Security", "Resilience", "Cleanup", "Documentation drift" })
            await Expect(report.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true, Level = 2 })).ToBeVisibleAsync();
        await Expect(report.Locator("#overview svg")).ToBeVisibleAsync();
        await Expect(report.Locator("#drift")).ToContainTextAsync("Standby warehouse route");
        await report.CloseAsync();
    }

    [Fact]
    public async Task Resilience_ranks_depended_on_resources_and_flags_those_without_zone_redundancy()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Resilience" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Resilience", Exact = true, Level = 1 })).ToBeVisibleAsync();
        var summary = page.GetByLabel("Resilience summary");
        await Expect(summary).ToContainTextAsync("1 in a single zone");
        await Expect(summary).ToContainTextAsync("1 not zone-redundant");

        var risk = page.GetByRole(AriaRole.Table, new() { Name = "Resources at risk from a zone outage" });
        var plan = risk.Locator("tbody tr").Filter(new() { HasText = "asp-northstar-commerce" });
        await Expect(plan).ToContainTextAsync("Zone redundancy is turned off");
        // The single-zone disk is not at risk, because nothing depends on it.
        await Expect(risk.Locator("tbody tr")).ToHaveCountAsync(1);
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Most depended-on resources" })).ToContainTextAsync("sb-northstar-orders");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Reliability recommendations" })).ToContainTextAsync("doesn't use availability zones");

        await plan.GetByRole(AriaRole.Button, new() { Name = "Trace impact" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]trace=impact"));
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]view=map"));
        await Expect(Chart.Locator(".map-node.trace-root")).ToContainTextAsync("asp-northstar-commerce");
        await Expect(Node("order-routing-api")).ToBeVisibleAsync();
        await Expect(Inspector.GetByLabel("Resilience")).ToContainTextAsync("Not zone-redundant");
        await Expect(Inspector.GetByLabel("Resilience")).ToContainTextAsync("rely on it: they depend on it, send it data or receive its data");
    }

    [Fact]
    public async Task Cleanup_lists_unused_resources_by_cost_with_empty_groups_and_advisor_savings()
    {
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Cleanup" }).ClickAsync();
        var summary = page.GetByLabel("Cleanup summary");
        await Expect(summary).ToContainTextAsync("2 unused resources");
        await Expect(summary).ToContainTextAsync("1 empty resource group");
        await Expect(summary).ToContainTextAsync("1 Advisor cost recommendation");

        var unused = page.GetByRole(AriaRole.Table, new() { Name = "Unused resources" });
        await Expect(unused.Locator("tbody tr")).ToHaveCountAsync(2);
        // The most expensive comes first.
        await Expect(unused.Locator("tbody tr").First).ToContainTextAsync("asp-northstar-legacy");
        await Expect(unused.Locator("tbody tr").Last).ToContainTextAsync("Unattached managed disk");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Empty resource groups" })).ToContainTextAsync("rg-northstar-future");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Cost recommendations" })).ToContainTextAsync(" a year");

        await unused.GetByRole(AriaRole.Button, new() { Name = "asp-northstar-legacy" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "asp-northstar-legacy", Exact = true, Level = 1 })).ToBeVisibleAsync();
        await Expect(Inspector.GetByLabel("Resilience")).ToContainTextAsync("App Service plan without apps");
        await Expect(Inspector.GetByLabel("Azure recommendations")).ToContainTextAsync("Delete the plan to stop its charges");
    }

    [Fact]
    public async Task Marks_added_changed_and_removed_resources_on_charts_and_lists_the_capture_timeline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await NavigateToIsolatedHostAsync(timeout.Token, seedHistory: true);
        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "Changes" }).ClickAsync();
        var summary = page.GetByLabel("Change summary");
        await Expect(summary).ToContainTextAsync("1 removed");
        await Expect(summary).ToContainTextAsync("2 changed");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Changed resources" })).ToContainTextAsync("Public network access Enabled → Disabled");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Capture timeline" }).Locator("tbody tr")).ToHaveCountAsync(2);

        // Security moved both ways, and Azure change history names who made each change.
        var security = page.GetByRole(AriaRole.Table, new() { Name = "Security changes" });
        await Expect(security.Locator("tr").Filter(new() { HasText = "sql-northstar-fulfillment" }).First).ToContainTextAsync("No longer public");
        await Expect(security.Locator("tr").Filter(new() { HasText = "legacy-orders-cache" }).First).ToContainTextAsync("Removed since the compared capture");
        await Expect(security.Locator("tr").Filter(new() { HasText = "SQL servers should have vulnerability assessment configured" })).ToContainTextAsync("New · High");
        await Expect(security.Locator("tr").Filter(new() { HasText = "Azure Cache for Redis should use private link" })).ToContainTextAsync("Resolved");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Changed resources" }).Locator("tr").Filter(new() { HasText = "asp-northstar-commerce" }))
            .ToContainTextAsync("maria.kowalska@northstar.example via Azure Portal");
        await Expect(page.GetByRole(AriaRole.Table, new() { Name = "Removed resources" })).ToContainTextAsync("jan.nowak@northstar.example via Azure Portal");
        // The platform's own change is left out.
        var history = page.GetByRole(AriaRole.Table, new() { Name = "Azure change history" });
        await Expect(history.Locator("tbody tr")).ToHaveCountAsync(4);
        await Expect(history).Not.ToContainTextAsync("Azure platform");

        await Sidebar.GetByRole(AriaRole.Button, new() { Name = "rg-northstar-commerce" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex(@"[?&]compare="));
        await Expect(Chart.Locator(".map-node.removed")).ToContainTextAsync("legacy-orders-cache");
        await Expect(Chart.Locator(".map-node.removed")).ToContainTextAsync("Removed");
        await Expect(Node("asp-northstar-commerce")).ToContainTextAsync("Changed");
        await Node("asp-northstar-commerce").ClickAsync();
        await Expect(Inspector.Locator(".facts")).ToContainTextAsync("SKU P1v2 → P1v3 · by maria.kowalska@northstar.example via Azure Portal");
        await Expect(Edge("Removed link", "order-routing-api", "legacy-orders-cache")).ToHaveTextAsync("Session cache");
        await Expect(Chart.GetByRole(AriaRole.Button, new() { Name = "Open legacy-orders-cache" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Opens_a_comparison_link_before_the_compared_capture_has_been_read()
    {
        // The first read of an archived capture is asynchronous, so the page renders before its model exists. That happens
        // when a bookmarked comparison is opened, or a page reconnects, right after the visualiser starts.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var host = await NavigateToIsolatedHostAsync(timeout.Token, seedHistory: true);
        var earlier = host.RefreshService.Current.History[^1].Name;

        await page.GotoAsync($"{host.Address.TrimEnd('/')}/?view=changes&compare={earlier}");

        await Expect(page.GetByLabel("Change summary")).ToContainTextAsync("2 changed");
    }

    [Fact]
    public async Task Says_what_a_comparison_left_out_because_a_capture_could_not_read_it()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var host = await NavigateToIsolatedHostAsync(timeout.Token, seedHistory: true);
        var earlier = host.RefreshService.Current.History[^1].Name;
        var current = host.RefreshService.Current.Snapshot!;
        const string notice = "Subscription-scope collection unavailable or incomplete for Microsoft.Authorization/roleAssignments.";
        // The same capture, as if its role assignments couldn't be read.
        var gapped = current with
        {
            Resources = current.Resources.Where(resource => resource.Type != CaptureGap.RoleAssignments).ToArray(),
            Connections = current.Connections.Where(link => !link.From.Contains("/roleAssignments/", StringComparison.OrdinalIgnoreCase) &&
                !link.Evidence.StartsWith(CaptureGap.RoleAssignments + "/", StringComparison.Ordinal)).ToArray(),
            Notices = [.. current.Notices, notice],
            Gaps = [.. current.Gaps ?? [], CaptureGap.Collection(ArmScope.SubscriptionKey(current.Subscriptions[0].Id), CaptureGap.RoleAssignments,
                notice, transient: true)]
        };
        var before = SnapshotDiff.Compare(await host.RefreshService.LoadHistoryAsync(earlier, timeout.Token) ?? current, current).Summary;

        await SnapshotFile.PublishAsync(host.RefreshService.SnapshotPath, gapped, timeout.Token);
        await page.GotoAsync($"{host.Address.TrimEnd('/')}/?view=changes&compare={earlier}");

        var note = page.Locator(".changes-uncompared");
        await Expect(note).ToContainTextAsync("Not compared: 1 resource, 3 links, because part of a capture couldn't be read.");
        await note.Locator("summary").ClickAsync();
        await Expect(note).ToContainTextAsync("This capture: " + notice);
        // What the gap hides isn't reported as removed, and the real changes since the earlier capture still are.
        await Expect(page.GetByLabel("Change summary")).ToContainTextAsync($"{before.Removed} removed");
        await Expect(page.GetByLabel("Change summary")).ToContainTextAsync($"{before.RemovedLinks} removed link(s)");
        await Expect(page.GetByLabel("Change summary")).ToContainTextAsync($"{before.Changed} changed");
    }

    [Fact]
    public async Task Fits_the_chart_to_the_window_and_zooms_with_ctrl_and_the_wheel()
    {
        await ShowResourceMapAsync();
        var layer = Chart.Locator(".graph-layer");
        await page.GetByRole(AriaRole.Button, new() { Name = "Fit to screen", Exact = true }).ClickAsync();
        await Expect(layer).Not.ToHaveAttributeAsync("style", new Regex(@"scale\(1\)"));
        var fitted = await layer.GetAttributeAsync("style");

        await Chart.HoverAsync();
        await page.Keyboard.DownAsync("Control");
        await page.Mouse.WheelAsync(0, -120);
        await page.Keyboard.UpAsync("Control");
        await Expect(layer).Not.ToHaveAttributeAsync("style", fitted!);
    }

    private TopologyResource Resource(string name) =>
        fixture.Host.RefreshService.Current.Snapshot!.Resources.Single(resource => resource.Name == name);

    private async Task NavigateAsync(string address)
    {
        var response = await page.GotoAsync(address);
        Assert.Equal(200, response?.Status);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Azure topology", Exact = true })).ToBeVisibleAsync();
    }

    private async Task<SimulationHost> NavigateToIsolatedHostAsync(CancellationToken cancellationToken,
        bool includeSnapshot = true, bool autoAnalyse = true, bool seedHistory = false, IEnumerable<string>? arguments = null)
    {
        isolatedHost = await SimulationHost.StartAsync(0, cancellationToken, includeSnapshot, autoAnalyse, seedHistory, arguments);
        await NavigateAsync(isolatedHost.Address);
        return isolatedHost;
    }

    private ILocator Node(string name) => Chart.GetByTitle(name, new() { Exact = true });

    private ILocator Edge(string kind, string from, string to) =>
        Chart.GetByRole(AriaRole.Group, new() { Name = $"{kind} from {from} to {to}", Exact = true });

    private Task ShowResourceMapAsync() => Sidebar.GetByRole(AriaRole.Button, new() { Name = "Resource map", Exact = true }).ClickAsync();

    private Task OpenNodeAsync(string name) => Chart.GetByRole(AriaRole.Button, new() { Name = $"Open {name}", Exact = true }).ClickAsync();
}
