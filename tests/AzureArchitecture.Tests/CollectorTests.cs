using System.Text.Json;
using AzureArchitecture.Collector;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Tests;

public sealed class CollectorTests
{
    [Fact]
    public async Task Captures_inventory_and_subscription_scope_without_leaking_hidden_references()
    {
        var replay = new AzureCliReplay();
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        Assert.Equal("Northstar Distribution | Simulated Azure", snapshot.Subscription);
        Assert.Equal("11111111-1111-4111-8111-111111111111", snapshot.SubscriptionId);
        Assert.Equal(7, snapshot.Groups.Length);
        Assert.Contains(snapshot.Groups, group => group.Name == "rg-northstar-future");
        Assert.Equal(58, snapshot.Resources.Length);
        Assert.Equal(24, snapshot.Connections.Length);
        Assert.Equal(4, snapshot.Resources.Count(resource => resource.External));
        Assert.Equal(58, snapshot.Resources.Select(resource => resource.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(snapshot.Resources, resource => resource.Name == "ignored-settings-vault" ||
            resource.Id.Contains("33333333-3333-4333-8333-333333333333", StringComparison.Ordinal));

        var subscriptionTypes = snapshot.Resources.Where(resource => resource.Group.Length == 0 && !resource.External)
            .Select(resource => resource.Type).Order(StringComparer.Ordinal);
        Assert.Equal([
            "Microsoft.Authorization/policyAssignments", "Microsoft.Authorization/roleAssignments",
            "Microsoft.Consumption/budgets", "Microsoft.Insights/diagnosticSettings"
        ], subscriptionTypes);

        var app = Find(snapshot, "order-routing-api");
        Assert.Equal("app,linux", app.Kind);
        Assert.Equal("P1v3", Find(snapshot, "asp-northstar-commerce").Sku);
        Assert.All(snapshot.Connections, link =>
        {
            Assert.Equal(EvidenceSource.Azure, link.Source);
            Assert.Contains(snapshot.Resources, resource => resource.Id == link.From);
            Assert.Contains(snapshot.Resources, resource => resource.Id == link.To);
        });
    }

    [Theory]
    [InlineData("staging", "order-routing-api", "Microsoft.Web/sites/slots")]
    [InlineData("snet-apps", "vnet-northstar-commerce", "Microsoft.Network/virtualNetworks/subnets")]
    [InlineData("dispatch-evidence", "default", "Microsoft.Storage/storageAccounts/blobServices/containers")]
    [InlineData("warehouse-exports", "default", "Microsoft.Storage/storageAccounts/fileServices/shares")]
    [InlineData("warehouse-dispatch", "order-events", "Microsoft.ServiceBus/namespaces/topics/subscriptions")]
    [InlineData("returns-reconciliation", "order-returns", "Microsoft.ServiceBus/namespaces/topics/subscriptions")]
    [InlineData("telemetry-normalizer", "equipment-telemetry", "Microsoft.EventHub/namespaces/eventhubs/consumerGroups")]
    [InlineData("orders-route", "northstar-storefront", "Microsoft.Cdn/profiles/afdEndpoints/routes")]
    [InlineData("fulfillment-worker--000042", "fulfillment-worker", "Microsoft.App/containerApps/revisions")]
    public async Task Captures_nested_provider_resources(string name, string parent, string type)
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var child = Find(snapshot, name);

        Assert.Equal(type, child.Type);
        Assert.Equal("westeurope", child.Location);
        Assert.Contains(snapshot.Resources, resource => resource.Id == child.ParentId && resource.Name == parent);
        Assert.DoesNotContain(snapshot.Connections, link => link.From == child.Id && link.To == child.ParentId);
    }

    [Theory]
    [InlineData("order-routing-api", "asp-northstar-commerce", ConnectionKind.Dependency, "App Service hosting", "properties.serverFarmId")]
    [InlineData("order-routing-api", "id-northstar-commerce", ConnectionKind.Dependency, "Managed identity", "identity.userAssignedIdentities")]
    [InlineData("order-routing-api", "snet-apps", ConnectionKind.Dependency, "Subnet attachment", "properties.virtualNetworkSubnetId")]
    [InlineData("snet-apps", "nsg-commerce-workers", ConnectionKind.Dependency, "Network security policy", "properties.networkSecurityGroup.id")]
    [InlineData("hub-to-shared-transit", "shared-transit-vnet", ConnectionKind.DataFlow, "VNet peering", "properties.remoteVirtualNetwork.id")]
    [InlineData("pe-fulfillment-sql", "sql-northstar-fulfillment", ConnectionKind.DataFlow, "Private Link", "properties.privateLinkServiceConnections[].properties.privateLinkServiceId")]
    [InlineData("appi-order-routing", "law-northstar-operations", ConnectionKind.DataFlow, "Application telemetry → Log Analytics", "properties.WorkspaceResourceId")]
    [InlineData("alert-connectivity-change", "ag-northstar-operations", ConnectionKind.DataFlow, "Alert notification", "properties.actions.actionGroups[].actionGroupId")]
    [InlineData("export-subscription-activity", "group-audit-law", ConnectionKind.DataFlow, "Diagnostic logs → Log Analytics", "properties.workspaceId")]
    [InlineData("order-routing-origin", "order-routing-api", ConnectionKind.Reference, "ARM resource reference", "properties.azureOrigin.id")]
    public async Task Classifies_azure_relationships_and_preserves_direction_and_property_evidence(
        string source, string target, ConnectionKind kind, string channel, string evidence)
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var from = Find(snapshot, source).Id;
        var to = Find(snapshot, target).Id;

        Assert.Contains(new Connection(from, to, kind, channel, EvidenceSource.Azure, evidence), snapshot.Connections);
        Assert.DoesNotContain(snapshot.Connections, link => link.From == to && link.To == from && link.Channel == channel);
    }

    [Fact]
    public async Task Follows_arm_pagination_and_falls_back_to_alert_collection_when_show_fails()
    {
        var replay = new AzureCliReplay();
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        Assert.Equal("Azure collection elasticPools unavailable for sql-northstar-fulfillment (Microsoft.Sql/servers).",
            Assert.Single(snapshot.Notices));
        Assert.Contains(replay.Requests, request => request.Contains("$skiptoken=page-two", StringComparison.Ordinal));
        Assert.Contains(replay.Requests, request => request.Contains("/activityLogAlerts?api-version=2020-10-01", StringComparison.Ordinal));
        Assert.Single(replay.Requests, request => request.StartsWith("provider show --namespace Microsoft.Network ", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Connections, link => link.Evidence.StartsWith("properties.ipConfigurations[]", StringComparison.Ordinal) &&
            link.From == Find(snapshot, "snet-apps").Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retains_the_first_page_when_continuation_is_repeated_or_points_at_another_collection(bool repeat)
    {
        const string topics = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg-northstar-messaging" +
            "/providers/Microsoft.ServiceBus/namespaces/sb-northstar-orders/topics?api-version=2024-01-01";
        var replay = new AzureCliReplay();
        var collector = new AzureCollector(async (token, arguments) =>
        {
            var result = await replay.ReadAsync(token, arguments);
            return arguments is ["rest", "--method", "get", "--url", topics, ..]
                ? JsonSerializer.SerializeToElement(new
                {
                    value = result.GetProperty("value"), nextLink = repeat ? topics : topics.Replace("/topics?", "/queues?")
                }) : result;
        }, 6);

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        Assert.Contains(snapshot.Resources, resource => resource.Name == "warehouse-dispatch");
        Assert.DoesNotContain(snapshot.Resources, resource => resource.Name == "order-returns");
        Assert.Contains("Azure collection topics unavailable for sb-northstar-orders (Microsoft.ServiceBus/namespaces).", snapshot.Notices);
        Assert.Single(replay.Requests, request => request.Contains(topics, StringComparison.Ordinal));
    }

    private static TopologyResource Find(AzureSnapshot snapshot, string name) =>
        Assert.Single(snapshot.Resources, resource => resource.Name == name);
}
