using System.Net;
using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

public sealed class SecurityAndCostTests
{
    [Fact]
    public async Task Captures_curated_network_and_security_settings_without_application_settings()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        Assert.Equal("httpsOnly=true, publicNetworkAccess=Enabled", Find(snapshot, "order-routing-api").Settings?.ToString());
        Assert.Equal("allowBlobPublicAccess=false, minimumTlsVersion=TLS1_2, networkDefaultAction=Deny, publicNetworkAccess=Enabled",
            Find(snapshot, "stnorthstarevidence").Settings?.ToString());
        Assert.Equal("externalIngress=false", Find(snapshot, "fulfillment-worker").Settings?.ToString());
        Assert.Equal("localAuthentication=Enabled, minimumTlsVersion=1.0, publicNetworkAccess=Enabled",
            Find(snapshot, "eh-northstar-telemetry").Settings?.ToString());
        Assert.Equal("zoneRedundant=false", Find(snapshot, "asp-northstar-commerce").Settings?.ToString());
        Assert.Equal("publicNetworkAccess=Disabled, zoneRedundant=true", Find(snapshot, "sb-northstar-orders").Settings?.ToString());
        Assert.Equal("zones=1", Find(snapshot, "disk-legacy-batch-os").Settings?.ToString());
        Assert.DoesNotContain(snapshot.Resources, resource => resource.Settings?.ToString().Contains("TEST_IGNORED") == true);
    }

    [Fact]
    public async Task Classifies_exposure_from_explicit_settings_and_lists_weak_settings_and_privileged_access()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var api = Find(snapshot, "order-routing-api");
        var identity = Find(snapshot, "id-northstar-commerce");
        var storage = Find(snapshot, "stnorthstarevidence");
        var resources = snapshot.Resources.Select(resource => resource.Id == api.Id
            ? resource with { Settings = new SettingSet([new("httpsOnly", "false"), new("publicNetworkAccess", "Enabled")]) } : resource).ToArray();
        var connections = snapshot.Connections.Append(new Connection(identity.Id, storage.Id, ConnectionKind.Access, "Owner",
            EvidenceSource.Azure, "Microsoft.Authorization/roleAssignments/owner")).ToArray();

        var review = SecurityReview.Analyse(resources, connections);

        Assert.Equal(Exposure.Public, review.ExposureOf(api.Id));
        Assert.Equal(Exposure.Restricted, review.ExposureOf(storage.Id));
        Assert.Equal(Exposure.Private, review.ExposureOf(Find(snapshot, "sql-northstar-fulfillment").Id));
        Assert.Equal(Exposure.Private, review.ExposureOf(Find(snapshot, "fulfillment-worker").Id));
        Assert.Equal(Exposure.Public, review.ExposureOf(Find(snapshot, "northstar-storefront").Id));
        Assert.Equal(Exposure.Unknown, review.ExposureOf(Find(snapshot, "asp-northstar-commerce").Id));
        Assert.Equal("Public network access is enabled for all networks", review.ExposureReason(api.Id));

        string[] Titles(string name) => review.Findings.Where(finding => finding.ResourceId == Find(snapshot, name).Id)
            .Select(finding => $"{finding.Severity}: {finding.Title}").ToArray();
        Assert.Equal(["High: Accepts plain HTTP", "Medium: Reachable from the internet"], Titles("order-routing-api"));
        Assert.Equal(["High: Allows TLS below 1.2", "Medium: Reachable from the internet", "Low: Key-based access enabled"],
            Titles("eh-northstar-telemetry"));
        Assert.Equal(["Low: Internet entry point"], Titles("northstar-storefront"));
        Assert.Equal("Its managed identity holds Owner on stnorthstarevidence.",
            Assert.Single(review.Findings, finding => finding.Title == "Privileged role assignment").Detail);
        Assert.Equal(FindingSeverity.High, review.Findings[0].Severity);
    }

    [Fact]
    public async Task Collects_thirty_days_of_cost_per_resource_across_pages_in_inventory_casing()
    {
        var replay = new AzureCliReplay { Options = new() { Costs = true } };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        var costs = Assert.IsType<CostSummary>(snapshot.Costs);
        Assert.Equal(29, costs.To.DayNumber - costs.From.DayNumber);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), costs.To);
        Assert.Equal(new ResourceCost(Find(snapshot, "order-routing-api").Id, 43.25m, "EUR"),
            Assert.Single(costs.Resources, cost => cost.ResourceId.EndsWith("/order-routing-api", StringComparison.Ordinal)));
        Assert.Contains(costs.Resources, cost => cost.ResourceId.EndsWith("/sites/retired-api", StringComparison.Ordinal) && cost.Amount == 1.1m);
        Assert.Equal(9, costs.Resources.Length);
        Assert.Equal(583.2m, costs.Resources.Sum(cost => cost.Amount));
        Assert.Contains(replay.Requests, request => request.Contains("$skiptoken=cost-two", StringComparison.Ordinal));
        Assert.True(snapshot.IsValid());
        Assert.Null((await new AzureCliReplay().CaptureAsync(CancellationToken.None)).Costs);
    }

    [Fact]
    public async Task Reports_a_notice_and_keeps_the_capture_when_cost_data_is_refused()
    {
        var snapshot = await new AzureCliReplay { CostsAvailable = false, Options = new() { Costs = true } }.CaptureAsync(CancellationToken.None);

        Assert.Empty(snapshot.Costs!.Resources);
        Assert.Contains("Cost data unavailable. Cost Management Reader access is required.", snapshot.Notices);
        Assert.Equal(60, snapshot.Resources.Length);
    }

    [Fact]
    public async Task Discards_costs_from_a_subscription_when_a_later_page_fails()
    {
        var replay = new AzureCliReplay();
        var collector = new AzureCollector((token, arguments) =>
        {
            if (arguments.Any(argument => argument.Contains("$skiptoken=cost-two", StringComparison.Ordinal)))
                throw new InvalidOperationException("Simulated cost continuation failure.");
            return replay.ReadAsync(token, arguments);
        }, 6, new() { Costs = true, ManagementGroup = AzureCliReplay.ManagementGroup });

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        var retained = Assert.Single(snapshot.Costs!.Resources);
        Assert.EndsWith("/shared-transit-vnet", retained.ResourceId);
        Assert.Equal(12m, retained.Amount);
        Assert.Single(snapshot.Notices, notice => notice.StartsWith("Cost data unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public void Public_ip_exposure_follows_only_recognized_azure_attachments()
    {
        var ip = Resource("Microsoft.Network/publicIPAddresses", "ip");
        var nic = Resource("Microsoft.Network/networkInterfaces", "nic");
        var configuration = nic with { Id = nic.Id + "/ipConfigurations/ipconfig", Name = "ipconfig",
            Type = nic.Type + "/ipConfigurations", ParentId = nic.Id };
        var vm = Resource("Microsoft.Compute/virtualMachines", "vm");
        var documentedVm = Resource("Microsoft.Compute/virtualMachines", "documented-vm");
        var dashboard = Resource("Microsoft.Portal/dashboards", "dashboard");
        var nsg = Resource("Microsoft.Network/networkSecurityGroups", "nsg");
        var nat = Resource("Microsoft.Network/natGateways", "nat");

        var review = SecurityReview.Analyse([ip, nic, configuration, vm, documentedVm, dashboard, nsg, nat],
        [
            Link(configuration, ip, "properties.publicIPAddress.id"),
            Link(vm, nic, "properties.networkProfile.networkInterfaces[].id"),
            Link(documentedVm, nic, "properties.networkProfile.networkInterfaces[].id") with { Source = EvidenceSource.Documentation },
            Link(dashboard, ip, "properties.ipConfigurations[].properties.publicIPAddress.id"),
            Link(nsg, nic, "properties.networkInterfaces[].id"),
            Link(nat, ip, "properties.publicIpAddresses[].id")
        ]);

        Assert.All(new[] { ip, nic, vm }, resource => Assert.Equal(Exposure.Public, review.ExposureOf(resource.Id)));
        Assert.All(new[] { documentedVm, dashboard, nsg, nat }, resource => Assert.Equal(Exposure.Unknown, review.ExposureOf(resource.Id)));
    }

    [Theory]
    [InlineData("""{"vnetConfiguration":{"internal":true}}""", Exposure.Private)]
    [InlineData("""{"publicNetworkAccess":"Disabled","vnetConfiguration":{"internal":false}}""", Exposure.Private)]
    [InlineData("""{"publicNetworkAccess":"Enabled"}""", Exposure.Public)]
    [InlineData("""{"vnetConfiguration":{"internal":false}}""", Exposure.Unknown)]
    [InlineData(null, Exposure.Unknown)]
    public void External_container_app_ingress_uses_the_host_environments_network_settings(string? properties, Exposure expected)
    {
        var app = Resource("Microsoft.App/containerApps", "app") with
        {
            Settings = new SettingSet([new(SettingSet.ExternalIngress, "true")])
        };
        using var document = JsonDocument.Parse($$"""{"properties":{{properties ?? "{}"}}}""");
        var environment = Resource("Microsoft.App/managedEnvironments", "environment") with { Settings = SettingSet.Read(document.RootElement) };
        var hosting = Link(app, environment, "properties.managedEnvironmentId");

        Assert.Equal(expected, SecurityReview.Analyse([app, environment], [hosting]).ExposureOf(app.Id));
        Assert.Equal(Exposure.Unknown, SecurityReview.Analyse([app], [hosting]).ExposureOf(app.Id));
        Assert.Equal(Exposure.Unknown, SecurityReview.Analyse([app, environment], [hosting with { Source = EvidenceSource.Documentation }]).ExposureOf(app.Id));
    }

    [Fact]
    public async Task Captures_every_enabled_subscription_below_a_management_group()
    {
        var replay = new AzureCliReplay { Options = new() { ManagementGroup = AzureCliReplay.ManagementGroup } };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        Assert.Equal(["11111111-1111-4111-8111-111111111111", "22222222-2222-4222-8222-222222222222"], snapshot.SubscriptionIds);
        Assert.Equal("77777777-7777-4777-8777-777777777777", snapshot.Subscriptions[1].TenantId);
        Assert.Equal(8, snapshot.Groups.Length);
        Assert.False(Find(snapshot, "shared-transit-vnet").External);
        Assert.Contains(replay.Requests, request => request.Contains("\"managementGroups\":[\"mg-northstar\"],\"query\":\"resources |",
            StringComparison.Ordinal));

        var narrowed = await new AzureCliReplay
        {
            Options = new() { ManagementGroup = AzureCliReplay.ManagementGroup, Subscriptions = ["Northstar Shared Network | Simulated Azure"] }
        }.CaptureAsync(CancellationToken.None);
        Assert.Equal(["22222222-2222-4222-8222-222222222222"], narrowed.SubscriptionIds);

        var unknown = new AzureCliReplay { Options = new() { ManagementGroup = "mg-unknown" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => unknown.CaptureAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Lists_resource_groups_per_subscription_when_resource_graph_is_unavailable()
    {
        var replay = new AzureCliReplay { ResourceGraphAvailable = false };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        Assert.Equal((await new AzureCliReplay().CaptureAsync(CancellationToken.None)).Groups, snapshot.Groups);
        Assert.Single(replay.Requests, request => request == "group list --subscription 11111111-1111-4111-8111-111111111111");
    }

    private static TopologyResource Find(AzureSnapshot snapshot, string name) =>
        Assert.Single(snapshot.Resources, resource => resource.Name == name);

    private static TopologyResource Resource(string type, string name) =>
        new($"/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/test/providers/{type}/{name}",
            name, type, "test", "westeurope", null, null, null);

    private static Connection Link(TopologyResource from, TopologyResource to, string evidence) =>
        new(from.Id, to.Id, ConnectionKind.Reference, "ARM resource reference", EvidenceSource.Azure, evidence);
}

public sealed class TransportTests
{
    [Fact]
    public async Task Retries_provider_metadata_on_the_next_read_after_a_failure()
    {
        var http = new ArmHttpReplay(new AzureCliReplay());
        http.Failures.Enqueue(HttpStatusCode.Forbidden);
        using var transport = http.CreateTransport();
        await transport.ReadAsync(CancellationToken.None, "account", "list");
        const string subscription = "11111111-1111-4111-8111-111111111111";
        var id = $"/subscriptions/{subscription}/resourceGroups/rg-northstar-commerce/providers/Microsoft.Web/sites/order-routing-api";
        string[] command = ["resource", "show", "--ids", id, "--subscription", subscription];

        var refused = await Assert.ThrowsAsync<AzureRequestException>(() => transport.ReadAsync(CancellationToken.None, command));
        var resource = await transport.ReadAsync(CancellationToken.None, command);

        // A refusal is not retried and is not mistaken for a transient failure.
        Assert.Equal(403, refused.Status);
        Assert.False(refused.Transient);
        Assert.Equal(1, refused.Attempts);

        Assert.Equal(id, resource.GetProperty("id").GetString(), ignoreCase: true);
        Assert.Equal(2, http.Requests.Count(request => request.EndsWith("/providers/Microsoft.Web?api-version=2021-04-01", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Does_not_retry_before_the_server_delay_even_when_fallback_backoff_is_shorter()
    {
        var http = new ArmHttpReplay(new AzureCliReplay()) { RetryAfter = TimeSpan.FromSeconds(30) };
        http.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        using var transport = http.CreateTransport();
        await transport.ReadAsync(CancellationToken.None, "account", "list");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ReadAsync(deadline.Token,
            "group", "list", "--subscription", "11111111-1111-4111-8111-111111111111"));

        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Reads_the_same_snapshot_over_https_with_one_token_and_no_azure_cli_process_per_request()
    {
        var expected = await new AzureCliReplay { Options = new() { Costs = true } }.CaptureAsync(CancellationToken.None);
        var http = new ArmHttpReplay(new AzureCliReplay());
        using var transport = http.CreateTransport();

        var snapshot = await new AzureCollector(transport.ReadAsync, 6, new() { Costs = true }).CollectAsync(CancellationToken.None);

        Assert.Equal(expected.Subscriptions, snapshot.Subscriptions);
        Assert.Equal(expected.Groups, snapshot.Groups);
        Assert.Equal(expected.Resources, snapshot.Resources);
        Assert.Equal(expected.Connections, snapshot.Connections);
        // Over HTTPS each notice also says what Azure answered.
        const string reason = " Azure Resource Manager answered HTTP 404 (NotFound).";
        Assert.All(snapshot.Notices, notice => Assert.EndsWith(reason, notice, StringComparison.Ordinal));
        Assert.Equal(expected.Notices, snapshot.Notices.Select(notice => notice[..^reason.Length]));
        Assert.Equal(expected.Costs!.Resources, snapshot.Costs!.Resources);
        Assert.Equal(expected.Recommendations, snapshot.Recommendations);
        Assert.Equal(["account list", "cloud show",
            "account get-access-token --resource https://management.core.windows.net/ --tenant 77777777-7777-4777-8777-777777777777"],
            http.CliRequests);
        Assert.True(http.Requests.Count > 20);
    }

    [Fact]
    public async Task Reads_resources_individually_over_https_when_resource_graph_is_unavailable()
    {
        var expected = await new AzureCliReplay { ResourceGraphAvailable = false }.CaptureAsync(CancellationToken.None);
        var http = new ArmHttpReplay(new AzureCliReplay { ResourceGraphAvailable = false });
        using var transport = http.CreateTransport();

        var snapshot = await new AzureCollector(transport.ReadAsync, 6).CollectAsync(CancellationToken.None);

        Assert.Equal(expected.Resources, snapshot.Resources);
        Assert.Equal(expected.Connections, snapshot.Connections);
        Assert.Contains(http.Requests, request => request.StartsWith("GET /subscriptions/11111111-1111-4111-8111-111111111111/resources?",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task Retries_throttled_requests_and_refuses_to_send_a_token_to_another_host()
    {
        var http = new ArmHttpReplay(new AzureCliReplay());
        http.Failures.Enqueue(System.Net.HttpStatusCode.TooManyRequests);
        http.Failures.Enqueue(System.Net.HttpStatusCode.ServiceUnavailable);
        using var transport = http.CreateTransport();
        await transport.ReadAsync(CancellationToken.None, "account", "list");
        const string subscription = "11111111-1111-4111-8111-111111111111";

        var groups = await transport.ReadAsync(CancellationToken.None, "group", "list", "--subscription", subscription);

        Assert.Equal(7, groups.GetArrayLength());
        Assert.Equal(3, http.Requests.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.ReadAsync(CancellationToken.None,
            "rest", "--method", "get", "--url", "https://example.invalid/subscriptions", "--subscription", subscription));
        Assert.Equal(3, http.Requests.Count);
    }
}
