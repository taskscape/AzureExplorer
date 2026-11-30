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

        Assert.Equal(new SubscriptionInfo("11111111-1111-4111-8111-111111111111", "Northstar Distribution | Simulated Azure",
            "77777777-7777-4777-8777-777777777777"), Assert.Single(snapshot.Subscriptions));
        Assert.Equal(7, snapshot.Groups.Length);
        Assert.Contains(snapshot.Groups, group => group.Name == "rg-northstar-future");
        Assert.Equal(60, snapshot.Resources.Length);
        Assert.Equal(26, snapshot.Connections.Length);
        Assert.Equal(4, snapshot.Resources.Count(resource => resource.External));
        Assert.Equal(60, snapshot.Resources.Select(resource => resource.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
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

    [Fact]
    public async Task Reads_child_collections_with_the_parent_api_version_when_the_provider_omits_the_child_type()
    {
        // Azure's provider metadata lists virtualNetworks and storageAccounts but not virtualNetworks/subnets or
        // storageAccounts/blobServices/containers, so the advertised child types are removed from the fixture.
        var replay = new AzureCliReplay();
        var collector = new AzureCollector(async (token, arguments) =>
        {
            var result = await replay.ReadAsync(token, arguments);
            if (arguments is not ["provider", "show", "--namespace", ("Microsoft.Network" or "Microsoft.Storage") and var provider, ..])
                return result;
            var parent = provider == "Microsoft.Network" ? "virtualNetworks" : "storageAccounts";
            var versions = result.GetProperty("resourceTypes")[0].GetProperty("apiVersions");
            return JsonSerializer.SerializeToElement(new { resourceTypes = new[] { new { resourceType = parent, apiVersions = versions } } });
        }, 6);

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        Assert.Equal("Microsoft.Network/virtualNetworks/subnets", Find(snapshot, "snet-apps").Type);
        Assert.Equal("Microsoft.Network/virtualNetworks/virtualNetworkPeerings", Find(snapshot, "hub-to-shared-transit").Type);
        Assert.Equal("Microsoft.Storage/storageAccounts/blobServices/containers", Find(snapshot, "dispatch-evidence").Type);
        Assert.Equal("Microsoft.Storage/storageAccounts/fileServices/shares", Find(snapshot, "warehouse-exports").Type);
        Assert.DoesNotContain(snapshot.Notices, notice => notice.Contains("Microsoft.Network", StringComparison.Ordinal) ||
            notice.Contains("Microsoft.Storage", StringComparison.Ordinal));
        Assert.Contains(replay.Requests, request => request.Contains("/subnets?api-version=2024-05-01", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("virtualNetworks/subnets", "virtualNetworks", true, "2024-05-01")]
    [InlineData("storageAccounts/blobServices/containers", "storageAccounts/blobServices", true, "2024-05-01")]
    [InlineData("storageAccounts/blobServices/containers", "storageAccounts", true, "2024-05-01")]
    [InlineData("servers/databases", "servers/databases", true, "2024-05-01")]
    [InlineData("virtualNetworks/subnets", "networkInterfaces", false, null)]
    public void Finds_the_api_version_of_the_nearest_advertised_type(string type, string advertised, bool found, string? version)
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [advertised] = "2024-05-01" };

        Assert.Equal(found, AzureCollector.TryFindApiVersion(versions, type, out var result));
        if (found)
            Assert.Equal(version, result);
    }

    [Fact]
    public async Task Names_each_parent_of_an_unavailable_child_collection_with_its_own_parents()
    {
        // Every blob service is called "default", so a notice naming only the blob service would merge the storage accounts.
        // The fixture has one storage account, so a copy of it is added to the inventory and answered like the original.
        const string original = "stnorthstarevidence", copy = "stnorthstararchive";
        var replay = new AzureCliReplay();
        var collector = new AzureCollector(async (token, arguments) =>
        {
            if (arguments is ["rest", "--method", "get", "--url", var url, ..] && url.Contains("/blobServices/default/containers?", StringComparison.Ordinal))
                throw new InvalidOperationException("Simulated failure.");
            if (arguments.Any(argument => argument.Contains(copy, StringComparison.Ordinal)))
                return Rename(await replay.ReadAsync(token, arguments.Select(argument => argument.Replace(copy, original)).ToArray()));
            var result = await replay.ReadAsync(token, arguments);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                rows.EnumerateArray().FirstOrDefault(row => row.TryGetProperty("id", out var id) &&
                    id.GetString()!.EndsWith("/storageAccounts/" + original, StringComparison.Ordinal)) is not { ValueKind: JsonValueKind.Object } account)
                return result;
            var page = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(result.GetRawText())!;
            page["data"] = JsonSerializer.SerializeToElement(rows.EnumerateArray().Append(Rename(account)));
            return JsonSerializer.SerializeToElement(page);
        }, 6);

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        Assert.Equal([
            $"Azure collection containers unavailable for {copy}/default (Microsoft.Storage/storageAccounts/blobServices).",
            $"Azure collection containers unavailable for {original}/default (Microsoft.Storage/storageAccounts/blobServices)."
        ], snapshot.Notices.Where(notice => notice.StartsWith("Azure collection containers ", StringComparison.Ordinal)));

        static JsonElement Rename(JsonElement element) => JsonDocument.Parse(element.GetRawText().Replace(original, copy)).RootElement.Clone();
    }

    [Fact]
    public async Task Reads_only_the_blob_service_of_a_blob_only_storage_account()
    {
        // Azure answers file, queue and table requests on a blob-only account with FeatureNotSupportedForAccount.
        var replay = new AzureCliReplay();
        var collector = new AzureCollector(async (token, arguments) =>
        {
            var result = await replay.ReadAsync(token, arguments);
            return JsonDocument.Parse(result.GetRawText().Replace("\"StorageV2\"", "\"BlockBlobStorage\"")).RootElement.Clone();
        }, 6);

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        Assert.Equal("BlockBlobStorage", Find(snapshot, "stnorthstarevidence").Kind);
        Assert.Equal("Microsoft.Storage/storageAccounts/blobServices/containers", Find(snapshot, "dispatch-evidence").Type);
        Assert.DoesNotContain(snapshot.Resources, resource => resource.Name == "warehouse-exports");
        Assert.DoesNotContain(replay.Requests, request => request.Contains("/fileServices", StringComparison.Ordinal) ||
            request.Contains("/queueServices", StringComparison.Ordinal) || request.Contains("/tableServices", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Notices, notice => notice.Contains("Microsoft.Storage", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Microsoft.Storage/storageAccounts", "StorageV2", "tableServices", true)]
    [InlineData("Microsoft.Storage/storageAccounts", "BlockBlobStorage", "blobServices", true)]
    [InlineData("Microsoft.Storage/storageAccounts", "blobstorage", "queueServices", false)]
    [InlineData("Microsoft.Storage/storageAccounts", "FileStorage", "fileServices", true)]
    [InlineData("Microsoft.Storage/storageAccounts", "FileStorage", "blobServices", false)]
    [InlineData("Microsoft.Storage/storageAccounts", null, "fileServices", true)]
    [InlineData("Microsoft.DocumentDB/databaseAccounts", "GlobalDocumentDB", "sqlDatabases", true)]
    [InlineData("Microsoft.DocumentDB/databaseAccounts", "GlobalDocumentDB", "mongodbDatabases", false)]
    [InlineData("Microsoft.DocumentDB/databaseAccounts", "MongoDB", "mongodbDatabases", true)]
    [InlineData("Microsoft.DocumentDB/databaseAccounts", "MongoDB", "sqlDatabases", false)]
    [InlineData("Microsoft.Web/sites", "BlockBlobStorage", "slots", true)]
    public void Reads_only_the_child_collections_an_account_kind_supports(string type, string? kind, string collection, bool supported) =>
        Assert.Equal(supported, AzureCollector.SupportsChildCollection(type, kind, collection));

    [Theory]
    [InlineData("/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg/providers/Microsoft.Storage/storageAccounts/stcontoso",
        "stcontoso")]
    [InlineData("/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg/providers/Microsoft.Storage/storageAccounts/stcontoso/blobServices/default",
        "stcontoso/default")]
    [InlineData("/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg/providers/Microsoft.Sql/servers/order-sql/providers/Microsoft.Insights/diagnosticSettings/diagnostics",
        "order-sql/diagnostics")]
    [InlineData("/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rg/providers/Microsoft.Web/sites/providers/slots/staging",
        "providers/staging")]
    [InlineData("not an ARM ID", "not an ARM ID")]
    public void Names_resources_with_the_resources_they_belong_to(string id, string expected) =>
        Assert.Equal(expected, ArmId.QualifiedName(id));

    [Fact]
    public async Task Reads_the_inventory_through_paged_resource_graph_queries_and_reads_only_rows_without_properties()
    {
        var replay = new AzureCliReplay();
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        var queries = replay.Requests.Where(request => request.StartsWith(
            $"rest --method post --url {AzureCollector.ResourceGraphPath} ", StringComparison.Ordinal) &&
            request.Contains("\"query\":\"resources |", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, queries.Length);
        Assert.Contains(queries, request => request.Contains("\"$skipToken\":\"offset-16\"", StringComparison.Ordinal));
        Assert.All(queries, request => Assert.Contains("\"subscriptions\":[\"11111111-1111-4111-8111-111111111111\"]", request));
        Assert.Equal([$"resource show --ids {Find(snapshot, "alert-connectivity-change").Id} --subscription 11111111-1111-4111-8111-111111111111"],
            replay.Requests.Where(request => request.StartsWith("resource show ", StringComparison.Ordinal)));
        Assert.DoesNotContain(replay.Requests, request => request.StartsWith("resource list ", StringComparison.Ordinal));
        // Resource groups come from one Resource Graph query too.
        Assert.DoesNotContain(replay.Requests, request => request.StartsWith("group list ", StringComparison.Ordinal));
        Assert.Equal(7, snapshot.Groups.Length);
    }

    [Fact]
    public async Task Falls_back_to_listing_and_reading_each_resource_when_resource_graph_is_unavailable()
    {
        var replay = new AzureCliReplay { ResourceGraphAvailable = false };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);
        var expected = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        Assert.Contains("Azure Resource Graph unavailable. Resource details were read individually.", snapshot.Notices);
        Assert.Equal(22, replay.Requests.Count(request => request.StartsWith("resource show ", StringComparison.Ordinal)));
        Assert.Equal(expected.Resources, snapshot.Resources);
        Assert.Equal(expected.Connections, snapshot.Connections);
    }

    [Fact]
    public async Task Links_managed_identities_to_the_resources_their_role_assignments_cover()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);

        Assert.Equal([
            new Connection(Find(snapshot, "fulfillment-worker").Id, Find(snapshot, "sb-northstar-orders").Id, ConnectionKind.Access,
                "Azure Service Bus Data Receiver", EvidenceSource.Azure, "Microsoft.Authorization/roleAssignments/bbbbbbbb-0000-4000-8000-000000000002"),
            new Connection(Find(snapshot, "id-northstar-commerce").Id, Find(snapshot, "stnorthstarevidence").Id, ConnectionKind.Access,
                "Storage Blob Data Contributor", EvidenceSource.Azure, "Microsoft.Authorization/roleAssignments/bbbbbbbb-0000-4000-8000-000000000001")
        ], snapshot.Connections.Where(link => link.Kind == ConnectionKind.Access).OrderBy(link => link.Channel, StringComparer.Ordinal));
        // Assignments at other scopes add no resources. The resource group grant has no single target resource.
        Assert.Single(snapshot.Resources, resource => resource.Type == "Microsoft.Authorization/roleAssignments");
    }

    [Theory]
    [InlineData(null, "application=orders, environment=production", "application=orders, environment=production")]
    [InlineData("*", "application=orders, environment=production, owner=orders-team@example.test", "application=orders, environment=production")]
    [InlineData("OWNER", "owner=orders-team@example.test", null)]
    [InlineData("none", null, null)]
    public async Task Captures_only_the_allowed_tag_keys_for_resources_and_groups(string? keys, string? resourceTags, string? groupTags)
    {
        var snapshot = await new AzureCliReplay { Options = new() { Tags = TagFilter.Parse(keys) } }.CaptureAsync(CancellationToken.None);

        Assert.Equal(resourceTags, Find(snapshot, "order-routing-api").Tags?.ToString());
        Assert.Equal(groupTags, Assert.Single(snapshot.Groups, group => group.Name == "rg-northstar-messaging").Tags?.ToString());
    }

    [Fact]
    public async Task Collects_several_subscriptions_by_name_or_id_and_keeps_their_groups_apart()
    {
        const string shared = "22222222-2222-4222-8222-222222222222";
        var replay = new AzureCliReplay { Options = new() { Subscriptions = ["northstar distribution | simulated azure", shared, shared] } };
        var snapshot = await replay.CaptureAsync(CancellationToken.None);

        Assert.True(snapshot.IsValid());
        Assert.Equal(["11111111-1111-4111-8111-111111111111", shared], snapshot.SubscriptionIds);
        Assert.Equal("Northstar Distribution | Simulated Azure + 1 more", snapshot.Title);
        Assert.Equal(8, snapshot.Groups.Length);
        Assert.Contains(snapshot.Groups, group => group.Key == ArmScope.ResourceGroupKey(shared, "rg-northstar-shared-connectivity"));
        var transit = Find(snapshot, "shared-transit-vnet");
        Assert.False(transit.External);
        Assert.Equal("environment=shared", transit.Tags?.ToString());
        Assert.Contains(snapshot.Connections, link => link.To == transit.Id && link.Channel == "VNet peering");
        // Three inventory pages, one page of resource groups, and one each of Defender and Advisor recommendations for both subscriptions.
        Assert.Equal(6, replay.Requests.Count(request => request.StartsWith("rest --method post ", StringComparison.Ordinal)));
        Assert.DoesNotContain(replay.Requests, request => request.StartsWith("group list ", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Notices, notice => notice.Contains("Shared Network", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rejects_a_subscription_that_azure_cli_does_not_know()
    {
        var replay = new AzureCliReplay { Options = new() { Subscriptions = ["Unknown subscription"] } };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => replay.CaptureAsync(CancellationToken.None));
        Assert.Equal("Subscription 'Unknown subscription' is not available to Azure CLI.", error.Message);
        Assert.Equal(["account list"], replay.Requests);
    }

    [Fact]
    public void Turns_an_expired_azure_cli_sign_in_into_the_command_that_fixes_it()
    {
        const string revoked = "ERROR: V2Error: invalid_grant AADSTS50173: The provided grant has expired due to it being revoked, a fresh " +
            "auth token is needed. The user might have changed or reset their password. Trace ID: 1930af6c-b59c-4b85-aa5c-33bd5fbc5300 " +
            "Correlation ID: aea24265-1940-4200-a25a-dcec743b38d0\nRun the command below to authenticate interactively; additional " +
            "arguments may be added as needed:\naz logout\naz login --tenant \"D9C863F3-C92A-4944-8F57-7911B9034922\" --scope " +
            "\"https://management.core.windows.net//.default\"\n";

        var error = AzureSignInException.FromCliError(revoked);

        Assert.Equal("Azure CLI needs a new sign-in (AADSTS50173). Run az login --tenant d9c863f3-c92a-4944-8f57-7911b9034922, then try again.",
            error!.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.Equal("Azure CLI needs a new sign-in. Run az login, then try again.",
            AzureSignInException.FromCliError("ERROR: Please run 'az login' to setup account.\n")!.Message);
        // Other failures keep their existing handling.
        Assert.Null(AzureSignInException.FromCliError("ERROR: (ResourceNotFound) The Resource 'Microsoft.Web/sites/app' was not found."));
        Assert.Null(AzureSignInException.FromCliError(""));
    }

    [Fact]
    public async Task Fails_the_capture_on_a_sign_in_failure_that_a_single_read_would_only_report_as_a_notice()
    {
        var replay = new AzureCliReplay();
        var failures = 0;
        var collector = new AzureCollector(async (token, arguments) =>
        {
            if (arguments.Any(argument => argument.Contains("securityresources", StringComparison.Ordinal)))
            {
                Interlocked.Increment(ref failures);
                throw new AzureSignInException("Azure CLI needs a new sign-in (AADSTS50173). Run az login, then try again.");
            }
            return await replay.ReadAsync(token, arguments);
        }, 6);

        // A refused recommendations query only adds a notice, but a missing sign-in would make the capture look
        // as if resources had been removed, so the last good capture is kept instead.
        var error = await Assert.ThrowsAsync<AzureSignInException>(() => collector.CollectAsync(CancellationToken.None));
        Assert.StartsWith("Azure CLI needs a new sign-in", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, failures);

        // The next capture starts afresh.
        var working = new AzureCollector(replay.ReadAsync, 6);
        Assert.NotEmpty((await working.CollectAsync(CancellationToken.None)).Resources);
    }

    [Fact]
    public async Task Reports_a_log_analytics_sign_in_failure_as_a_notice_and_keeps_the_capture()
    {
        var replay = new AzureCliReplay { Options = new() { TelemetryDays = 7 } };
        var collector = new AzureCollector((token, arguments) =>
            arguments.Contains(AzureCliReplay.LogAnalytics)
                ? throw new AzureSignInException("Azure CLI needs a new sign-in (AADSTS65001). Run az login, then try again.")
                : replay.ReadAsync(token, arguments), 6, replay.Options);

        var snapshot = await collector.CollectAsync(CancellationToken.None);

        Assert.DoesNotContain(snapshot.Connections, link => link.Source == EvidenceSource.Telemetry);
        Assert.Contains("Application Insights calls unavailable from law-northstar-operations. Azure CLI needs a new sign-in (AADSTS65001). " +
            "Run az login, then try again.", snapshot.Notices);
    }

    private static TopologyResource Find(AzureSnapshot snapshot, string name) =>
        Assert.Single(snapshot.Resources, resource => resource.Name == name);
}
