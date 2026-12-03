using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AzureArchitecture.Topology;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AzureArchitecture.Collector;

public delegate Task<JsonElement> ReadAzureCli(CancellationToken cancellationToken, params string[] arguments);

public sealed record CollectorOptions
{
    // Subscription IDs or names known to Azure CLI. An empty list selects the Azure CLI default subscription.
    public IReadOnlyList<string> Subscriptions { get; init; } = [];
    // A management group ID. Every enabled subscription below it is captured, narrowed by Subscriptions when both are set.
    public string? ManagementGroup { get; init; }
    public TagFilter Tags { get; init; } = TagFilter.Default;
    // Reads actual cost per resource from Cost Management. The identity needs Cost Management Reader.
    public bool Costs { get; init; }
    public int CostDays { get; init; } = 30;
    // Days of Resource Graph change history to keep, up to 14. 0 skips it, because it names who made each change.
    public int ChangeDays { get; init; }
    // Days of Application Insights dependency calls to read, up to 30. 0 skips them. The identity needs to read the
    // Log Analytics workspaces that the Application Insights resources send their telemetry to.
    public int TelemetryDays { get; init; }
    // The longest a capture may take, retries and waits for throttling included. Zero or less means no limit.
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
    // The pause before reads that failed because of throttling, a timeout or an outage are tried once more.
    public TimeSpan RetryPause { get; init; } = TimeSpan.FromSeconds(10);
    // The longest that second try waits when Azure asked for a longer wait than one request may stall for, as Storage
    // does when a capture uses up its five-minute allowance of management reads. Reads asked to wait longer stay gaps.
    public TimeSpan MaxThrottleWait { get; init; } = TimeSpan.FromMinutes(6);
}

public sealed class AzureCollector(ReadAzureCli read, int parallelism, CollectorOptions? options = null, ILogger? logger = null)
{
    public AzureCollector(AzureCli cli, int parallelism, CollectorOptions? options = null, ILogger? logger = null)
        : this(cli.ReadAsync, parallelism, options, logger) { }

    private readonly ILogger logger = logger ?? NullLogger.Instance;

    public const string ResourceGraphPath = "/providers/Microsoft.ResourceGraph/resources?api-version=2024-04-01";
    public const string ResourceGraphQuery =
        "resources | project id, name, type, location, kind, sku, identity, managedBy, tags, properties, zones | order by id asc";
    public const string DefenderQuery =
        "securityresources | where type =~ 'microsoft.security/assessments' | where tostring(properties.status.code) =~ 'Unhealthy' " +
        "| project id, resourceId = tostring(properties.resourceDetails.Id), title = tostring(properties.displayName), " +
        "severity = tostring(properties.metadata.severity) | order by id asc";
    public const string AdvisorQuery =
        "advisorresources | where type =~ 'microsoft.advisor/recommendations' | project id, resourceId = tostring(properties.resourceMetadata.resourceId), " +
        "category = tostring(properties.category), impact = tostring(properties.impact), problem = tostring(properties.shortDescription.problem), " +
        "solution = tostring(properties.shortDescription.solution), annualSavings = todouble(properties.extendedProperties.annualSavingsAmount), " +
        "savings = todouble(properties.extendedProperties.savingsAmount), currency = tostring(properties.extendedProperties.savingsCurrency) | order by id asc";
    public const int MaximumChangeDays = 14;
    private const int MaximumChangeRecords = 5000;
    public const string ResourceGroupQuery =
        "resourcecontainers | where type =~ 'microsoft.resources/subscriptions/resourcegroups' | project id, name, location, tags | order by id asc";
    public const string SubscriptionQuery =
        "resourcecontainers | where type =~ 'microsoft.resources/subscriptions' | project subscriptionId, name, tenantId, " +
        "state = tostring(properties.state) | order by subscriptionId asc";
    public const string CostQueryVersion = "2023-11-01";
    private const string RoleAssignments = "Microsoft.Authorization/roleAssignments";
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static readonly (string Type, string Version, string? Filter)[] SubscriptionCollections =
    [
        // Unfiltered, so assignments at resource scopes are available for managed identity access links.
        (RoleAssignments, "2022-04-01", null),
        ("Microsoft.Authorization/policyAssignments", "2025-03-01", "atExactScope()"),
        ("Microsoft.Consumption/budgets", "2024-08-01", null),
        ("Microsoft.Insights/diagnosticSettings", "2021-05-01-preview", null)
    ];

    private static readonly IReadOnlyDictionary<string, string[]> ChildCollections =
        new Dictionary<string, string[]>(Ids)
        {
            ["Microsoft.Web/sites"] = ["slots"],
            ["Microsoft.Sql/servers"] = ["databases", "elasticPools"],
            ["Microsoft.Storage/storageAccounts"] = ["blobServices", "fileServices", "queueServices", "tableServices"],
            ["Microsoft.Storage/storageAccounts/blobServices"] = ["containers"],
            ["Microsoft.Storage/storageAccounts/fileServices"] = ["shares"],
            ["Microsoft.Storage/storageAccounts/queueServices"] = ["queues"],
            ["Microsoft.Storage/storageAccounts/tableServices"] = ["tables"],
            ["Microsoft.ServiceBus/namespaces"] = ["queues", "topics"],
            ["Microsoft.ServiceBus/namespaces/topics"] = ["subscriptions"],
            ["Microsoft.EventHub/namespaces"] = ["eventhubs"],
            ["Microsoft.EventHub/namespaces/eventhubs"] = ["consumerGroups"],
            ["Microsoft.DocumentDB/databaseAccounts"] = ["sqlDatabases", "mongodbDatabases"],
            ["Microsoft.DocumentDB/databaseAccounts/sqlDatabases"] = ["containers"],
            ["Microsoft.DocumentDB/databaseAccounts/mongodbDatabases"] = ["collections"],
            ["Microsoft.CognitiveServices/accounts"] = ["deployments"],
            ["Microsoft.Communication/emailServices"] = ["domains"],
            ["Microsoft.Network/virtualNetworks"] = ["subnets", "virtualNetworkPeerings"],
            ["Microsoft.Cdn/profiles"] = ["afdEndpoints", "originGroups"],
            ["Microsoft.Cdn/profiles/afdEndpoints"] = ["routes"],
            ["Microsoft.Cdn/profiles/originGroups"] = ["origins"],
            ["Microsoft.App/containerApps"] = ["revisions"]
        };

    // Some account kinds offer only part of their type's child collections, and Azure answers the others with an
    // error such as FeatureNotSupportedForAccount. Those collections are not read, so they add no notice. An unknown
    // kind is read in full.
    public static bool SupportsChildCollection(string parentType, string? kind, string collection)
    {
        if (string.IsNullOrEmpty(kind))
            return true;
        if (parentType.Equals("Microsoft.Storage/storageAccounts", StringComparison.OrdinalIgnoreCase))
        {
            if (kind.Equals("BlobStorage", StringComparison.OrdinalIgnoreCase) || kind.Equals("BlockBlobStorage", StringComparison.OrdinalIgnoreCase))
                return collection.Equals("blobServices", StringComparison.OrdinalIgnoreCase);
            if (kind.Equals("FileStorage", StringComparison.OrdinalIgnoreCase))
                return collection.Equals("fileServices", StringComparison.OrdinalIgnoreCase);
        }
        else if (parentType.Equals("Microsoft.DocumentDB/databaseAccounts", StringComparison.OrdinalIgnoreCase))
        {
            if (kind.Equals("MongoDB", StringComparison.OrdinalIgnoreCase))
                return collection.Equals("mongodbDatabases", StringComparison.OrdinalIgnoreCase);
            if (kind.Equals("GlobalDocumentDB", StringComparison.OrdinalIgnoreCase))
                return collection.Equals("sqlDatabases", StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private readonly CollectorOptions settings = options ?? new CollectorOptions();
    private readonly SignInGuard guard = new(read);
    // Log queries are read without the sign-in guard, so a workspace that refuses its token only adds a notice.
    private readonly ReadAzureCli logs = read;
    private ReadAzureCli read => guard.ReadAsync;

    // Only the names of changed properties are kept, never their values.
    public static string ChangeQuery(int days) =>
        "resourcechanges | extend changedAt = todatetime(properties.changeAttributes.timestamp) " +
        $"| where changedAt > ago({Math.Clamp(days, 1, MaximumChangeDays)}d) | project id, resourceId = tostring(properties.targetResourceId), changedAt, " +
        "changeType = tostring(properties.changeType), changedBy = tostring(properties.changeAttributes.changedBy), " +
        "changedByType = tostring(properties.changeAttributes.changedByType), clientType = tostring(properties.changeAttributes.clientType), " +
        $"operation = tostring(properties.changeAttributes.operation), changes = properties.changes | order by changedAt desc, id asc | limit {MaximumChangeRecords}";

    // A sign-in failure fails the whole capture, even where a single read would only add a notice: a tenant that
    // couldn't be read would otherwise look as if its resources had been removed.
    // Each capture has its own correlation ID, sent to Azure and written on its log lines, and a time limit.
    public async Task<AzureSnapshot> CollectAsync(CancellationToken cancellationToken)
    {
        guard.Reset();
        var capture = new AzureCapture();
        using var flow = capture.Begin();
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["CaptureId"] = capture.CorrelationId });
        var started = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        DateTimeOffset? deadline = null;
        if (settings.Timeout > TimeSpan.Zero)
        {
            limit.CancelAfter(settings.Timeout);
            deadline = DateTimeOffset.UtcNow + settings.Timeout;
        }
        try
        {
            var snapshot = await CaptureAsync(deadline, limit.Token);
            if (guard.Failure is { } failure)
                throw failure;
            AzureLog.CaptureCompleted(logger, capture.CorrelationId, Elapsed(), snapshot.Resources.Count(resource => !resource.External),
                snapshot.Connections.Length, snapshot.Notices.Length, capture.Requests, capture.Retries, capture.Throttled, capture.Failed);
            return snapshot;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var timeout = new AzureCaptureTimeoutException(settings.Timeout);
            Failed(timeout);
            throw timeout;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Failed(error);
            throw;
        }

        long Elapsed() => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        void Failed(Exception error) => AzureLog.CaptureFailed(logger, capture.CorrelationId, Elapsed(), error.Message, capture.Requests,
            capture.Retries, capture.Throttled, capture.Failed);
    }

    // Adds a notice for something the capture couldn't read, with Azure's reason when there is one, and logs it with
    // the request's details. Returns the notice as added.
    private string Gap(ConcurrentBag<string> notices, string notice, Exception? error = null)
    {
        var request = error as AzureRequestException;
        var text = request is null ? notice : notice + " " + request.Explanation;
        notices.Add(text);
        // A sign-in failure fails the whole capture, which is logged once with its reason.
        if (error is AzureSignInException)
            return text;
        if (request is not null)
            AzureLog.CaptureGap(logger, text, request.Message, request.RequestId, request.CorrelationId, request.Transient);
        else if (error is not null)
            AzureLog.CaptureGapWithCause(logger, text, error.Message);
        else
            AzureLog.CaptureGapWithoutCause(logger, text);
        return text;
    }

    // A hint about missing access is only given when the failure wasn't throttling, a timeout or an outage.
    private static bool Transient(Exception error) => error is AzureRequestException { Transient: true };

    // What one capture found it couldn't read: notices for people, gaps for comparisons, and reads to try again.
    private sealed class Report
    {
        // When the capture runs out of time, or null without a time limit.
        public DateTimeOffset? Deadline { get; init; }
        public ConcurrentBag<string> Notices { get; } = new();
        public ConcurrentBag<CaptureGap> Gaps { get; } = new();
        public ConcurrentBag<PendingRead> Retries { get; } = new();
    }

    // A read that failed transiently. Area describes what it would leave out if it fails again.
    private sealed record PendingRead(string Notice, Func<string, bool, CaptureGap> Area, Func<CancellationToken, Task> Read, Exception Error)
    {
        public DateTimeOffset? RetryAt => (Error as AzureRequestException)?.RetryAt;
    }

    // Time kept back for the rest of a capture after waiting out throttling, so the wait doesn't make it run out of time.
    private static readonly TimeSpan CaptureReserve = TimeSpan.FromMinutes(2);

    // Retry-After is given in whole seconds, so a retry waits a moment past it.
    private static readonly TimeSpan RetryMargin = TimeSpan.FromSeconds(1);

    // Records a part of Azure the capture couldn't read. With a retry, a transient failure is queued for one more try
    // at the end of the capture instead.
    private void Missed(Report report, string notice, Exception error, Func<string, bool, CaptureGap> area,
        Func<CancellationToken, Task>? retry = null)
    {
        if (retry is not null && Transient(error))
        {
            report.Retries.Add(new PendingRead(notice, area, retry, error));
            return;
        }
        var text = Gap(report.Notices, notice, error);
        if (error is not AzureSignInException)
            report.Gaps.Add(area(text, Transient(error)));
    }

    // Throttling and outages are usually over within seconds, so reads that failed that way are tried once more
    // after a pause. A read that fails again becomes a gap.
    // Azure can ask for a wait of minutes, as Storage does once a capture has used up its allowance of management reads.
    // The second try then waits until Azure takes requests again, up to MaxThrottleWait, and only while the capture
    // has time left to finish. A read that would have to wait longer becomes a gap without being sent again too soon.
    private async Task RetryAsync(Report report, ParallelOptions options)
    {
        var pending = report.Retries.ToArray();
        report.Retries.Clear();
        if (pending.Length == 0)
            return;
        var now = DateTimeOffset.UtcNow;
        var longest = settings.MaxThrottleWait;
        if (report.Deadline is { } deadline && deadline - now - CaptureReserve < longest)
            longest = deadline - now - CaptureReserve;
        var pause = settings.RetryPause;
        var ready = new List<PendingRead>();
        foreach (var retry in pending)
        {
            // A read Azure asked to wait no longer than the usual pause for is tried again as before, however little
            // time the capture has left. Only a longer wait is held against the limit.
            var wait = retry.RetryAt is { } at ? at - now + RetryMargin : TimeSpan.Zero;
            if (wait > settings.RetryPause && wait > longest)
            {
                Missed(report, retry.Notice, retry.Error, retry.Area);
                continue;
            }
            ready.Add(retry);
            if (wait > pause)
                pause = wait;
        }
        if (ready.Count == 0)
            return;
        AzureLog.RetryingReads(logger, ready.Count, (long)pause.TotalMilliseconds);
        if (pause > TimeSpan.Zero)
            await Task.Delay(pause, options.CancellationToken);
        await Parallel.ForEachAsync(ready, options, async (retry, token) =>
        {
            try
            {
                await retry.Read(token);
                AzureLog.ReadRecovered(logger, retry.Notice);
            }
            catch (Exception error) when (error is InvalidOperationException or JsonException)
            {
                Missed(report, retry.Notice, error, retry.Area);
            }
        });
    }

    private async Task<AzureSnapshot> CaptureAsync(DateTimeOffset? deadline, CancellationToken cancellationToken)
    {
        var accounts = await read(cancellationToken, "account", "list");
        var subscriptions = string.IsNullOrWhiteSpace(settings.ManagementGroup)
            ? SelectSubscriptions(accounts)
            : await SelectManagementGroupAsync(accounts, settings.ManagementGroup.Trim(), cancellationToken);
        var multiple = subscriptions.Length > 1;
        AzureLog.CaptureStarted(logger, AzureCapture.Current?.CorrelationId ?? "", subscriptions.Length);
        var report = new Report { Deadline = deadline };
        var notices = report.Notices;
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };

        var groupsTask = ReadGroupsAsync(subscriptions, cancellationToken);
        var inventoryTask = ReadInventoryAsync(subscriptions, notices, cancellationToken);
        var recommendationsTask = ReadRecommendationsAsync(subscriptions, report, cancellationToken);
        var changesTask = settings.ChangeDays > 0 ? ReadChangeLogAsync(subscriptions, notices, cancellationToken) : Task.FromResult<ChangeLog?>(null);
        await Task.WhenAll(groupsTask, inventoryTask);

        var groups = (await groupsTask).OrderBy(group => group.Name, Ids).ThenBy(group => group.SubscriptionId, Ids).ToArray();
        var details = new ConcurrentDictionary<string, JsonElement>(Ids);
        var versions = new ConcurrentDictionary<string, Lazy<Task<Dictionary<string, string>>>>(Ids);
        var alerts = new ConcurrentDictionary<string, Lazy<Task<Dictionary<string, JsonElement>>>>(Ids);

        await Parallel.ForEachAsync(await inventoryTask, options, async (item, token) =>
        {
            if (!TryResource(item, TagFilter.None, out var resource))
            {
                Gap(notices, "Azure returned a resource with an unsupported identifier.");
                return;
            }
            // Resource Graph rows carry provider properties. Rows without them are read individually.
            if (Value(item, "properties").ValueKind == JsonValueKind.Object)
            {
                details[resource.Id] = item;
                return;
            }

            var subscription = resource.SubscriptionId;
            async Task ShowAsync(CancellationToken readToken) =>
                details[resource.Id] = await read(readToken, "resource", "show", "--ids", resource.Id, "--subscription", subscription);
            try
            {
                await ShowAsync(token);
            }
            catch (InvalidOperationException error)
            {
                if (resource.Type.Equals("Microsoft.Insights/activityLogAlerts", StringComparison.OrdinalIgnoreCase))
                {
                    var scope = resource.Id[..resource.Id.LastIndexOf("/providers/", StringComparison.OrdinalIgnoreCase)];
                    var inScope = await alerts.GetOrAdd(scope, key => new Lazy<Task<Dictionary<string, JsonElement>>>(
                        () => ReadAlertsAsync(key, subscription, cancellationToken))).Value;
                    if (inScope.TryGetValue(resource.Id, out var listedAlert))
                    {
                        details[resource.Id] = listedAlert;
                        return;
                    }
                }
                // The listed row keeps the resource in the capture without its settings until a later read succeeds.
                details[resource.Id] = item;
                Missed(report, $"Azure details unavailable for {QualifiedName(resource)} ({resource.Type}).", error,
                    (text, transient) => CaptureGap.Details(resource.Id, text, transient), ShowAsync);
            }
        });

        var assignments = new ConcurrentBag<JsonElement>();
        var collections = subscriptions.SelectMany(subscription =>
            SubscriptionCollections.Select(collection => (Subscription: subscription, Collection: collection)));
        await Parallel.ForEachAsync(collections, options, async (entry, token) =>
        {
            var (subscription, collection) = entry;
            var path = $"/subscriptions/{subscription.Id}/providers/{collection.Type}";
            var prefix = path + "/";
            async Task ListAsync(CancellationToken readToken)
            {
                await foreach (var item in ReadCollectionAsync(path, collection.Version, subscription.Id, readToken, collection.Filter))
                {
                    if (collection.Type == RoleAssignments)
                        assignments.Add(item);
                    // Authorization endpoints return assignments at other scopes too. The ID identifies the owning scope.
                    if (TryResource(item, TagFilter.None, out var resource) && resource.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        resource.Id.AsSpan(prefix.Length).IndexOf('/') < 0)
                        details[resource.Id] = item;
                }
            }
            try
            {
                await ListAsync(token);
            }
            catch (InvalidOperationException error)
            {
                Missed(report, $"Subscription-scope collection unavailable or incomplete for {collection.Type}{In(subscription, multiple)}.", error,
                    (text, transient) => CaptureGap.Collection(ArmScope.SubscriptionKey(subscription.Id), collection.Type, text, transient), ListAsync);
            }
        });

        var expanded = new HashSet<string>(Ids);
        async Task ExpandAsync(bool final)
        {
            while (true)
            {
                var pending = details.Values.Select(item => TryResource(item, TagFilter.None, out var resource) ? resource : null)
                    .OfType<TopologyResource>().Where(r => ChildCollections.ContainsKey(r.Type) && expanded.Add(r.Id)).ToArray();
                if (pending.Length == 0)
                    break;

                await Parallel.ForEachAsync(pending, options, async (parent, token) =>
                {
                    foreach (var collection in ChildCollections[parent.Type].Where(child => SupportsChildCollection(parent.Type, parent.Kind, child)))
                    {
                        async Task ListChildrenAsync(CancellationToken readToken)
                        {
                            var provider = parent.Type.Split('/')[0];
                            string version;
                            if (parent.Type.Equals("Microsoft.CognitiveServices/accounts", StringComparison.OrdinalIgnoreCase))
                            {
                                // Foundry's deployments List operation is not always advertised by provider metadata.
                                version = "2025-06-01";
                            }
                            else
                            {
                                var apiVersions = await ProviderVersionsAsync(versions, provider, parent.SubscriptionId, cancellationToken);
                                if (!TryFindApiVersion(apiVersions, parent.Type[(provider.Length + 1)..] + "/" + collection, out version))
                                    throw new InvalidOperationException("No ARM API version available.");
                            }

                            await ReadChildrenAsync(parent, collection, version, details, readToken);
                        }
                        try
                        {
                            await ListChildrenAsync(token);
                        }
                        catch (Exception error) when (error is InvalidOperationException or JsonException)
                        {
                            Missed(report, $"Azure collection {collection} unavailable for {QualifiedName(parent)} ({parent.Type}).", error,
                                (text, transient) => CaptureGap.Collection(parent.Id, parent.Type + "/" + collection, text, transient),
                                final ? null : ListChildrenAsync);
                        }
                    }
                });
            }
        }
        await ExpandAsync(final: false);
        await RetryAsync(report, options);
        // Resources read on the second try can have child collections of their own.
        await ExpandAsync(final: true);

        var roleNames = new ConcurrentDictionary<string, string>(Ids);
        if (!assignments.IsEmpty)
        {
            await Parallel.ForEachAsync(subscriptions, options, async (subscription, token) =>
            {
                try
                {
                    await foreach (var role in ReadCollectionAsync($"/subscriptions/{subscription.Id}/providers/Microsoft.Authorization/roleDefinitions",
                        "2022-04-01", subscription.Id, token))
                        roleNames.TryAdd(GetString(role, "name"), GetString(Value(role, "properties"), "roleName"));
                }
                catch (InvalidOperationException error)
                {
                    Missed(report, $"Role definitions unavailable{In(subscription, multiple)}. Access links use a generic label.", error,
                        (text, transient) => CaptureGap.Collection(ArmScope.SubscriptionKey(subscription.Id), CaptureGap.RoleDefinitions, text, transient));
                }
            });
        }

        var costs = settings.Costs ? await ReadCostsAsync(subscriptions, multiple, notices, options) : null;
        var snapshot = Project(subscriptions, groups, details.Values, assignments, roleNames, notices, costs,
            await recommendationsTask, await changesTask, report.Gaps);
        return settings.TelemetryDays > 0 ? await AddObservedCallsAsync(snapshot, options) : snapshot;
    }

    // Provider API versions are read once per capture. A failed read is forgotten, so a retry reads them again.
    private async Task<Dictionary<string, string>> ProviderVersionsAsync(
        ConcurrentDictionary<string, Lazy<Task<Dictionary<string, string>>>> versions, string provider, string subscription,
        CancellationToken cancellationToken)
    {
        var lookup = versions.GetOrAdd(provider, key => new Lazy<Task<Dictionary<string, string>>>(
            () => ReadProviderVersionsAsync(key, subscription, cancellationToken)));
        try
        {
            return await lookup.Value;
        }
        catch
        {
            versions.TryRemove(new KeyValuePair<string, Lazy<Task<Dictionary<string, string>>>>(provider, lookup));
            throw;
        }
    }

    // Reads the dependency calls that each Application Insights resource recorded in its Log Analytics workspace and
    // adds those between captured resources. Requests go to the cloud's Log Analytics API, the only host besides
    // Resource Manager that the collector calls.
    private async Task<AzureSnapshot> AddObservedCallsAsync(AzureSnapshot snapshot, ParallelOptions options)
    {
        var notices = new ConcurrentBag<string>(snapshot.Notices);
        var to = DateTimeOffset.UtcNow;
        var days = Math.Clamp(settings.TelemetryDays, 1, ObservedCalls.MaximumDays);
        var byId = snapshot.Resources.ToDictionary(resource => resource.Id, Ids);
        var components = snapshot.Resources.Where(resource => !resource.External &&
            Ids.Equals(resource.Type, "Microsoft.Insights/components")).ToArray();
        // Each workspace with the subscription of a component that sends to it, which selects the tenant for the token.
        var workspaces = snapshot.Connections.Where(link => link.Source == EvidenceSource.Azure &&
                Ids.Equals(byId.GetValueOrDefault(link.From)?.Type, "Microsoft.Insights/components") &&
                Ids.Equals(byId.GetValueOrDefault(link.To)?.Type, "Microsoft.OperationalInsights/workspaces"))
            .GroupBy(link => link.To, Ids).ToDictionary(group => group.Key, group => ArmScope.SubscriptionOf(group.First().From), Ids);
        var unconnected = components.Count(component => !snapshot.Connections.Any(link => Ids.Equals(link.From, component.Id) &&
            workspaces.ContainsKey(link.To)));
        if (unconnected > 0)
            Gap(notices, $"{unconnected} Application Insights resource(s) send to no captured Log Analytics workspace, so their calls weren't read.");
        if (workspaces.Count == 0)
            return snapshot with { Notices = Sorted(notices), Telemetry = new TelemetryWindow(to.AddDays(-days), to, 0) };

        string endpoint;
        try
        {
            var cloud = await read(options.CancellationToken, "cloud", "show");
            endpoint = GetString(Value(cloud, "endpoints"), "logAnalyticsResourceId").TrimEnd('/');
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("No Log Analytics endpoint.");
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            Gap(notices, "Azure CLI did not report the cloud's Log Analytics endpoint, so Application Insights calls weren't read.", error);
            return snapshot with { Notices = Sorted(notices) };
        }

        var body = JsonSerializer.Serialize(new { query = ObservedCalls.Query(days), timespan = $"P{days}D" });
        var rows = new ConcurrentBag<DependencyRow>();
        var answered = 0;
        await Parallel.ForEachAsync(workspaces, options, async (workspace, token) =>
        {
            var path = string.Join('/', workspace.Key.Split('/').Select(Uri.EscapeDataString));
            try
            {
                var response = await logs(token, "rest", "--method", "post", "--url", $"{endpoint}/v1{path}/query",
                    "--resource", endpoint, "--body", body, "--subscription", workspace.Value);
                foreach (var row in ObservedCalls.ReadRows(response).ToArray())
                    rows.Add(row);
                Interlocked.Increment(ref answered);
                // The rows that came back are still used: observed calls are only counted, never compared between captures.
                if (ObservedCalls.PartialError(response) is { } partial)
                    Gap(notices, $"Application Insights calls from {byId.GetValueOrDefault(workspace.Key)?.Name ?? workspace.Key.Split('/')[^1]} " +
                        $"may be incomplete. Log Analytics returned only part of the result ({partial}).");
            }
            catch (Exception error) when (error is InvalidOperationException or JsonException or KeyNotFoundException)
            {
                Gap(notices, $"Application Insights calls unavailable from {byId.GetValueOrDefault(workspace.Key)?.Name ?? workspace.Key.Split('/')[^1]}." +
                    (error is AzureSignInException ? " " + error.Message
                        : Transient(error) ? "" : " Reading the workspace's logs requires Reader or Log Analytics Reader."), error);
            }
        });

        if (answered == 0)
            return snapshot with { Notices = Sorted(notices) };
        var (links, unmatched) = ObservedCalls.Match(rows, snapshot.Resources);
        return snapshot with
        {
            Connections = snapshot.Connections.Concat(links).OrderBy(link => link.From, Ids).ThenBy(link => link.To, Ids)
                .ThenBy(link => link.Evidence, StringComparer.Ordinal).ToArray(),
            Notices = Sorted(notices),
            Telemetry = new TelemetryWindow(to.AddDays(-days), to, unmatched)
        };

        static string[] Sorted(IEnumerable<string> items) => items.Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    private string? ManagementGroupScope => string.IsNullOrWhiteSpace(settings.ManagementGroup) ? null : settings.ManagementGroup.Trim();

    // Resource Graph rows for the captured subscriptions. A management group scope can return others.
    private async Task<IEnumerable<JsonElement>> ReadCapturedRowsAsync(string query, SubscriptionInfo[] subscriptions,
        CancellationToken cancellationToken)
    {
        var rows = await ReadResourceGraphAsync(query, subscriptions, subscriptions[0].Id, ManagementGroupScope, cancellationToken);
        return rows.Where(row => subscriptions.Any(subscription =>
            Ids.Equals(subscription.Id, ArmScope.SubscriptionOf(GetString(row, "resourceId")))));
    }

    // Unhealthy Defender for Cloud assessments and Advisor recommendations. Each source that cannot be read adds a
    // notice. Null means neither could be read.
    private async Task<AzureRecommendation[]?> ReadRecommendationsAsync(SubscriptionInfo[] subscriptions, Report report,
        CancellationToken cancellationToken)
    {
        var found = new List<AzureRecommendation>();
        var read = 0;
        try
        {
            foreach (var row in await ReadCapturedRowsAsync(DefenderQuery, subscriptions, cancellationToken))
            {
                if (GetString(row, "title") is { Length: > 0 } title)
                    found.Add(new AzureRecommendation(GetString(row, "resourceId"), RecommendationSource.Defender, "Security",
                        Severity(GetString(row, "severity")), title));
            }
            read++;
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            Missed(report, "Microsoft Defender for Cloud recommendations unavailable.", error,
                (text, transient) => CaptureGap.Recommendations(RecommendationSource.Defender, text, transient));
        }

        try
        {
            foreach (var row in await ReadCapturedRowsAsync(AdvisorQuery, subscriptions, cancellationToken))
            {
                var problem = GetString(row, "problem");
                var solution = GetString(row, "solution");
                if (problem.Length == 0 && solution.Length == 0)
                    continue;
                var annual = Number(row, "annualSavings");
                var savings = annual ?? Number(row, "savings");
                found.Add(new AzureRecommendation(GetString(row, "resourceId"), RecommendationSource.Advisor,
                    GetString(row, "category") is { Length: > 0 } category ? category : "Other", Severity(GetString(row, "impact")),
                    problem.Length > 0 ? problem : solution, solution.Length > 0 && !solution.Equals(problem, StringComparison.Ordinal) ? solution : null,
                    savings is > 0 ? Math.Round(savings.Value, 2) : null,
                    savings is > 0 && GetString(row, "currency") is { Length: > 0 } currency ? currency : null,
                    savings is > 0 && annual is not null));
            }
            read++;
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            Missed(report, "Azure Advisor recommendations unavailable.", error,
                (text, transient) => CaptureGap.Recommendations(RecommendationSource.Advisor, text, transient));
        }

        return read == 0 ? null : found.Where(item => ArmScope.SubscriptionOf(item.ResourceId).Length > 0)
            .DistinctBy(item => (item.ResourceId.ToUpperInvariant(), item.Source, item.Title)).ToArray();

        static FindingSeverity Severity(string value) => value.ToLowerInvariant() switch
        {
            "high" => FindingSeverity.High,
            "medium" => FindingSeverity.Medium,
            _ => FindingSeverity.Low
        };
    }

    // Who changed which resource during the requested days, from Resource Graph change history.
    private async Task<ChangeLog?> ReadChangeLogAsync(SubscriptionInfo[] subscriptions, ConcurrentBag<string> notices,
        CancellationToken cancellationToken)
    {
        var from = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(settings.ChangeDays, 1, MaximumChangeDays));
        try
        {
            var records = new List<ResourceChangeRecord>();
            foreach (var row in await ReadCapturedRowsAsync(ChangeQuery(settings.ChangeDays), subscriptions, cancellationToken))
            {
                if (!ArmId.TryParse(GetString(row, "resourceId"), out _) ||
                    !DateTimeOffset.TryParse(GetString(row, "changedAt"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var changedAt) || changedAt < from)
                    continue;
                var properties = Value(row, "changes") is { ValueKind: JsonValueKind.Object } changes
                    ? changes.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).Take(20).ToArray() : [];
                records.Add(new ResourceChangeRecord(GetString(row, "resourceId"), changedAt.ToUniversalTime(),
                    GetString(row, "changeType") is { Length: > 0 } type ? type : "Update",
                    Blank(GetString(row, "changedBy")), Blank(GetString(row, "changedByType")), Blank(GetString(row, "clientType")),
                    Blank(GetString(row, "operation")), properties));
            }
            return new ChangeLog(from, records.OrderByDescending(record => record.ChangedAt).ThenBy(record => record.ResourceId, Ids).ToArray());
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            Gap(notices, "Azure change history unavailable. Changes are not attributed.", error);
            return null;
        }

        static string? Blank(string value) => value.Length == 0 ? null : value;
    }

    private static decimal? Number(JsonElement item, string property) =>
        Value(item, property) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var number) ? number : null;

    private async Task<SubscriptionInfo[]> SelectManagementGroupAsync(JsonElement accounts, string managementGroup,
        CancellationToken cancellationToken)
    {
        // Resource Graph requests are pinned to a known subscription, which selects the tenant for the token.
        var pin = (accounts.ValueKind != JsonValueKind.Array ? null : accounts.EnumerateArray()
            .Where(account => Guid.TryParse(GetString(account, "id"), out _))
            .OrderByDescending(account => Value(account, "isDefault").ValueKind == JsonValueKind.True)
            .Select(account => GetString(account, "id")).FirstOrDefault())
            ?? throw new InvalidOperationException("Azure CLI did not report a subscription to query the management group from.");

        var rows = await ReadResourceGraphAsync(SubscriptionQuery, [], pin, managementGroup, cancellationToken);
        var found = rows.Where(row => Guid.TryParse(GetString(row, "subscriptionId"), out _) &&
                !GetString(row, "state").Equals("Disabled", StringComparison.OrdinalIgnoreCase) &&
                !GetString(row, "state").Equals("Deleted", StringComparison.OrdinalIgnoreCase))
            .Select(row => new SubscriptionInfo(GetString(row, "subscriptionId"),
                GetString(row, "name") is { Length: > 0 } name ? name : GetString(row, "subscriptionId"),
                GetString(row, "tenantId") is { Length: > 0 } tenant ? tenant : null))
            .DistinctBy(subscription => subscription.Id, Ids).ToArray();
        if (settings.Subscriptions.Count > 0)
            found = found.Where(subscription => settings.Subscriptions.Any(requested =>
                Ids.Equals(requested.Trim(), subscription.Id) || Ids.Equals(requested.Trim(), subscription.Name))).ToArray();
        return found.Length > 0 ? found
            : throw new InvalidOperationException($"Management group '{managementGroup}' contains no enabled subscription that can be read.");
    }

    // Resource groups come from one Resource Graph query. If it cannot be read, each subscription's groups are listed.
    private async Task<ResourceGroup[]> ReadGroupsAsync(SubscriptionInfo[] subscriptions, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await ReadResourceGraphAsync(ResourceGroupQuery, subscriptions, subscriptions[0].Id, null, cancellationToken);
            return rows.Select(row => (Row: row, Subscription: ArmScope.SubscriptionOf(GetString(row, "id"))))
                .Where(entry => subscriptions.Any(subscription => Ids.Equals(subscription.Id, entry.Subscription)) &&
                    GetString(entry.Row, "name").Length > 0)
                .Select(entry => new ResourceGroup(GetString(entry.Row, "name"), GetString(entry.Row, "location"),
                    subscriptions.First(subscription => Ids.Equals(subscription.Id, entry.Subscription)).Id,
                    TagSet.From(Value(entry.Row, "tags"), settings.Tags)))
                .ToArray();
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            var lists = await Task.WhenAll(subscriptions.Select(async subscription =>
                (await read(cancellationToken, "group", "list", "--subscription", subscription.Id)).EnumerateArray()
                    .Select(group => new ResourceGroup(GetString(group, "name"), GetString(group, "location"), subscription.Id,
                        TagSet.From(Value(group, "tags"), settings.Tags))).ToArray()));
            return lists.SelectMany(list => list).ToArray();
        }
    }

    // Actual cost per resource for the last complete days, from the Cost Management query API.
    private async Task<CostSummary> ReadCostsAsync(SubscriptionInfo[] subscriptions, bool multiple, ConcurrentBag<string> notices,
        ParallelOptions options)
    {
        var to = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var from = to.AddDays(1 - Math.Clamp(settings.CostDays, 1, 365));
        var body = JsonSerializer.Serialize(new
        {
            type = "ActualCost",
            timeframe = "Custom",
            timePeriod = new { from = $"{from:yyyy-MM-dd}T00:00:00Z", to = $"{to:yyyy-MM-dd}T23:59:59Z" },
            dataset = new
            {
                granularity = "None",
                aggregation = new { totalCost = new { name = "Cost", function = "Sum" } },
                grouping = new[] { new { type = "Dimension", name = "ResourceId" } }
            }
        });

        var totals = new ConcurrentDictionary<(string Id, string Currency), decimal>();
        await Parallel.ForEachAsync(subscriptions, options, async (subscription, token) =>
        {
            var path = $"/subscriptions/{subscription.Id}/providers/Microsoft.CostManagement/query";
            string? next = $"{path}?api-version={CostQueryVersion}";
            var pages = new HashSet<string>(StringComparer.Ordinal);
            var subscriptionTotals = new Dictionary<(string Id, string Currency), decimal>();
            try
            {
                while (next is not null)
                {
                    if (!pages.Add(next))
                        throw new InvalidOperationException("Repeated Cost Management continuation URL.");
                    var page = await read(token, "rest", "--method", "post", "--url", next, "--body", body, "--subscription", subscription.Id);
                    var properties = Value(page, "properties");
                    if (Value(properties, "rows") is not { ValueKind: JsonValueKind.Array } rows ||
                        Value(properties, "columns") is not { ValueKind: JsonValueKind.Array } columns)
                        throw new InvalidOperationException("Unexpected Cost Management response.");
                    var names = columns.EnumerateArray().Select(column => GetString(column, "name")).ToList();
                    var cost = names.FindIndex(name => name is "Cost" or "PreTaxCost" or "CostUSD");
                    var id = names.FindIndex(name => name.Equals("ResourceId", StringComparison.OrdinalIgnoreCase));
                    var currency = names.FindIndex(name => name.Equals("Currency", StringComparison.OrdinalIgnoreCase));
                    if (cost < 0 || id < 0)
                        throw new InvalidOperationException("Unexpected Cost Management columns.");
                    foreach (var row in rows.EnumerateArray())
                    {
                        var cells = row.EnumerateArray().ToArray();
                        if (cells.Length != names.Count || cells[cost].ValueKind != JsonValueKind.Number ||
                            cells[id].GetString() is not { Length: > 0 } resourceId || !ArmId.TryParse(resourceId, out _))
                            continue;
                        var unit = currency >= 0 && cells[currency].GetString() is { Length: > 0 } value ? value : "";
                        var key = (resourceId.ToLowerInvariant(), unit);
                        subscriptionTotals[key] = subscriptionTotals.GetValueOrDefault(key) + cells[cost].GetDecimal();
                    }

                    var link = GetString(properties, "nextLink");
                    next = null;
                    if (link.Length == 0)
                        continue;
                    var relative = Uri.TryCreate(link, UriKind.Absolute, out var continuation) ? continuation.PathAndQuery : link;
                    if (!relative.Split('?', 2)[0].Equals(path, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Unexpected Cost Management continuation URL.");
                    next = relative;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or JsonException or FormatException)
            {
                Gap(notices, $"Cost data unavailable{In(subscription, multiple)}." +
                    (Transient(error) ? "" : " Cost Management Reader access is required."), error);
                return;
            }
            foreach (var (key, amount) in subscriptionTotals)
                totals.AddOrUpdate(key, amount, (_, sum) => sum + amount);
        });

        return new CostSummary(from, to, totals.Select(entry => new ResourceCost(entry.Key.Id, Math.Round(entry.Value, 2), entry.Key.Currency))
            .OrderBy(cost => cost.ResourceId, Ids).ThenBy(cost => cost.Currency, StringComparer.Ordinal).ToArray());
    }

    private static string In(SubscriptionInfo subscription, bool multiple) => multiple ? $" in {subscription.Name}" : "";

    private SubscriptionInfo[] SelectSubscriptions(JsonElement accounts)
    {
        var available = accounts.ValueKind != JsonValueKind.Array ? [] : accounts.EnumerateArray()
            .Where(account => Guid.TryParse(GetString(account, "id"), out _))
            .Select(account => (Info: new SubscriptionInfo(GetString(account, "id"),
                    GetString(account, "name") is { Length: > 0 } name ? name : GetString(account, "id"),
                    GetString(account, "tenantId") is { Length: > 0 } tenant ? tenant : null),
                Default: Value(account, "isDefault").ValueKind == JsonValueKind.True))
            .ToArray();

        if (settings.Subscriptions.Count == 0)
        {
            return available.Where(account => account.Default).Select(account => account.Info).Take(1).ToArray() is [var selected]
                ? [selected]
                : throw new InvalidOperationException("Azure CLI did not report a default subscription ID.");
        }

        return settings.Subscriptions.Select(value => value.Trim()).Where(value => value.Length > 0).Select(requested =>
                available.Where(account => account.Info.Id.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
                        account.Info.Name.Equals(requested, StringComparison.OrdinalIgnoreCase))
                    .Select(account => account.Info).FirstOrDefault()
                ?? throw new InvalidOperationException($"Subscription '{requested}' is not available to Azure CLI."))
            .DistinctBy(subscription => subscription.Id, Ids).ToArray() is { Length: > 0 } chosen
            ? chosen
            : throw new InvalidOperationException("No subscription was selected.");
    }

    // One paged Resource Graph query replaces a CLI process per resource. If Resource Graph cannot be read,
    // the ARM inventory is listed per subscription and each resource is read individually.
    private async Task<List<JsonElement>> ReadInventoryAsync(SubscriptionInfo[] subscriptions, ConcurrentBag<string> notices,
        CancellationToken cancellationToken)
    {
        try
        {
            // A management group scope keeps the request small for a large tenant. Rows are kept to the selected subscriptions.
            var group = string.IsNullOrWhiteSpace(settings.ManagementGroup) ? null : settings.ManagementGroup.Trim();
            var rows = await ReadResourceGraphAsync(ResourceGraphQuery, subscriptions, subscriptions[0].Id, group, cancellationToken);
            return group is null ? rows : rows.Where(row => subscriptions.Any(subscription =>
                Ids.Equals(subscription.Id, ArmScope.SubscriptionOf(GetString(row, "id"))))).ToList();
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            // Reading each resource on its own takes one request per resource. While Resource Graph is throttled or failing,
            // that would add load in the middle of an outage, so the capture fails and can be tried again later.
            if (error is AzureRequestException { Transient: true } busy)
            {
                AzureLog.NoFallbackWhileThrottled(logger, busy.Explanation);
                throw;
            }
            Gap(notices, "Azure Resource Graph unavailable. Resource details were read individually.", error);
            var lists = await Task.WhenAll(subscriptions.Select(subscription =>
                read(cancellationToken, "resource", "list", "--subscription", subscription.Id)));
            return lists.SelectMany(list => list.EnumerateArray()).ToList();
        }
    }

    private async Task<List<JsonElement>> ReadResourceGraphAsync(string query, SubscriptionInfo[] subscriptions, string pin,
        string? managementGroup, CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement>();
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? skipToken = null;
        do
        {
            var requestOptions = new Dictionary<string, object> { ["resultFormat"] = "objectArray", ["$top"] = 1000 };
            if (skipToken is not null)
                requestOptions["$skipToken"] = skipToken;
            var request = new Dictionary<string, object>();
            if (managementGroup is not null)
                request["managementGroups"] = new[] { managementGroup };
            else
                request["subscriptions"] = subscriptions.Select(subscription => subscription.Id).ToArray();
            request["query"] = query;
            request["options"] = requestOptions;
            var page = await read(cancellationToken, "rest", "--method", "post", "--url", ResourceGraphPath, "--body",
                JsonSerializer.Serialize(request), "--subscription", pin);
            if (Value(page, "data") is not { ValueKind: JsonValueKind.Array } data)
                throw new InvalidOperationException("Unexpected Azure Resource Graph response.");
            rows.AddRange(data.EnumerateArray());

            skipToken = GetString(page, "$skipToken") is { Length: > 0 } next ? next : null;
            if (skipToken is not null && !tokens.Add(skipToken))
                throw new InvalidOperationException("Repeated Azure Resource Graph continuation token.");
        } while (skipToken is not null);
        return rows;
    }

    private async Task<Dictionary<string, string>> ReadProviderVersionsAsync(
        string provider, string subscription, CancellationToken cancellationToken)
    {
        var metadata = await read(cancellationToken, "provider", "show", "--namespace", provider,
            "--subscription", subscription);
        var result = new Dictionary<string, string>(Ids);
        foreach (var type in Value(metadata, "resourceTypes").EnumerateArray())
        {
            var versions = Value(type, "apiVersions").EnumerateArray().Select(item => item.GetString()!)
                .Where(version => !string.IsNullOrEmpty(version)).OrderDescending(StringComparer.Ordinal).ToArray();
            var version = versions.FirstOrDefault(version => version.Length == 10) ?? versions.FirstOrDefault();
            if (version is not null)
                result[GetString(type, "resourceType")] = version;
        }
        return result;
    }

    // Providers don't advertise every child type: Microsoft.Network omits virtualNetworks/subnets, Microsoft.Storage
    // omits storageAccounts/blobServices/containers and Microsoft.DocumentDB omits databaseAccounts/sqlDatabases.
    // A child is served with its parent's API versions, so an unadvertised type uses its nearest advertised ancestor.
    public static bool TryFindApiVersion(IReadOnlyDictionary<string, string> versions, string resourceType, out string version)
    {
        for (var type = resourceType; ; type = type[..type.LastIndexOf('/')])
        {
            if (versions.TryGetValue(type, out version!))
                return true;
            if (!type.Contains('/'))
                return false;
        }
    }

    // Names a child resource with its parents, such as stcontoso/default for a blob service. Many children share a name
    // like "default", and notices are de-duplicated, so the bare name would merge notices about different parents.
    private static string QualifiedName(TopologyResource resource) => ArmId.QualifiedName(resource.Id);

    private async Task ReadChildrenAsync(TopologyResource parent, string collection, string version,
        ConcurrentDictionary<string, JsonElement> details, CancellationToken cancellationToken)
    {
        await foreach (var child in ReadCollectionAsync(parent.Id + "/" + collection, version, parent.SubscriptionId, cancellationToken))
        {
            if (TryResource(child, TagFilter.None, out var resource) && resource.Id.StartsWith(parent.Id + "/", StringComparison.OrdinalIgnoreCase))
                details.TryAdd(resource.Id, child);
        }
    }

    private async Task<Dictionary<string, JsonElement>> ReadAlertsAsync(
        string scope, string subscription, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, JsonElement>(Ids);
        try
        {
            await foreach (var alert in ReadCollectionAsync(scope + "/providers/Microsoft.Insights/activityLogAlerts",
                "2020-10-01", subscription, cancellationToken))
                result[GetString(alert, "id")] = alert;
        }
        catch (InvalidOperationException)
        {
            // Keep any pages already returned. The caller reports an unavailable alert if its ID was not returned.
        }
        return result;
    }

    private async IAsyncEnumerable<JsonElement> ReadCollectionAsync(string armPath, string version,
        string subscription, [EnumeratorCancellation] CancellationToken cancellationToken, string? filter = null)
    {
        var path = string.Join('/', armPath.Split('/').Select(Uri.EscapeDataString));
        string? next = path + "?api-version=" + Uri.EscapeDataString(version);
        if (filter is not null)
            next += "&%24filter=" + Uri.EscapeDataString(filter);
        var pages = new HashSet<string>(StringComparer.Ordinal);
        while (next is not null)
        {
            if (!pages.Add(next))
                throw new InvalidOperationException("Repeated ARM continuation URL.");

            var page = await read(cancellationToken, "rest", "--method", "get", "--url", next,
                "--subscription", subscription);
            if (Value(page, "value") is not { ValueKind: JsonValueKind.Array } children)
                throw new InvalidOperationException("Unexpected ARM collection response.");
            foreach (var child in children.EnumerateArray())
                yield return child;

            var link = GetString(page, "nextLink");
            next = null;
            if (link.Length == 0)
                continue;
            // Keep continuation requests on the same ARM collection, using the CLI's configured cloud.
            var relative = Uri.TryCreate(link, UriKind.Absolute, out var continuation) && continuation.Scheme is "https" or "http"
                ? continuation.PathAndQuery
                : link;
            if (!Uri.UnescapeDataString(relative.Split('?', 2)[0]).Equals(Uri.UnescapeDataString(path), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected ARM continuation URL.");
            next = relative;
        }
    }

    private AzureSnapshot Project(SubscriptionInfo[] subscriptions, ResourceGroup[] groups, IEnumerable<JsonElement> details,
        IEnumerable<JsonElement> assignments, IReadOnlyDictionary<string, string> roleNames, IEnumerable<string> notices,
        CostSummary? costs, AzureRecommendation[]? recommendations, ChangeLog? changeLog, IEnumerable<CaptureGap> gaps)
    {
        var resources = new Dictionary<string, TopologyResource>(Ids);
        var connections = new List<Connection>();
        var inventory = details.Select(item => (Item: item,
                Resource: TryResource(item, settings.Tags, out var r) ? r with { Settings = SettingSet.Read(item) } : null))
            .Where(entry => entry.Resource is not null).Select(entry => (entry.Item, Resource: entry.Resource!)).ToArray();

        foreach (var (_, resource) in inventory)
            resources[resource.Id] = resource;

        foreach (var (item, resource) in inventory)
        {
            Walk(Value(item, "properties"), resource, "properties", resources, connections);
            Walk(Value(item, "managedBy"), resource, "managedBy", resources, connections);
            Walk(Value(item, "identity"), resource, "identity", resources, connections);
        }
        AddAccess(inventory, assignments, roleNames, connections);

        foreach (var id in connections.SelectMany(connection => new[] { connection.To, connection.From }).Distinct(Ids))
        {
            if (!resources.ContainsKey(id) && ArmId.TryParse(id, out var target))
                resources[id] = target with { External = true };
        }

        var projected = connections
            .GroupBy(c => (From: c.From.ToUpperInvariant(), To: c.To.ToUpperInvariant(), c.Kind, c.Channel, c.Evidence))
            .Select(group => group.First()).OrderBy(c => c.From, Ids).ThenBy(c => c.To, Ids)
            .ThenBy(c => c.Evidence, StringComparer.Ordinal).ToArray();
        // Cost Management, Defender, Advisor and change history can report lower-case IDs. Captured resources keep their ARM casing.
        string Cased(string id) => resources.TryGetValue(id, out var owner) ? owner.Id : id;
        return new AzureSnapshot(AzureSnapshot.CurrentVersion, DateTimeOffset.UtcNow, subscriptions, groups,
            resources.Values.OrderBy(r => r.Id, Ids).ToArray(), projected,
            notices.Distinct().Order(StringComparer.Ordinal).ToArray(),
            costs is null ? null : costs with { Resources = costs.Resources.Select(cost => cost with { ResourceId = Cased(cost.ResourceId) }).ToArray() },
            recommendations?.Select(item => item with { ResourceId = Cased(item.ResourceId) })
                .OrderBy(item => item.Severity).ThenBy(item => item.ResourceId, Ids).ThenBy(item => item.Title, StringComparer.Ordinal).ToArray(),
            changeLog is null ? null : changeLog with
            {
                Records = changeLog.Records.Select(record => record with { ResourceId = Cased(record.ResourceId) }).ToArray()
            },
            Gaps: gaps.Distinct().OrderBy(gap => gap.Scope, Ids).ThenBy(gap => gap.Type, Ids)
                .ThenBy(gap => gap.Description, StringComparer.Ordinal).ToArray() is { Length: > 0 } found ? found : null);
    }

    // A role assignment to a managed identity becomes a link from the resource holding that identity to the
    // resource it can access. Assignments at resource group or subscription scope have no single target and are skipped.
    private static void AddAccess((JsonElement Item, TopologyResource Resource)[] inventory, IEnumerable<JsonElement> assignments,
        IReadOnlyDictionary<string, string> roleNames, List<Connection> connections)
    {
        var principals = new Dictionary<string, string>(Ids);
        foreach (var (item, resource) in inventory)
        {
            if (GetString(Value(item, "identity"), "principalId") is { Length: > 0 } systemAssigned)
                principals.TryAdd(systemAssigned, resource.Id);
            if (Ids.Equals(resource.Type, "Microsoft.ManagedIdentity/userAssignedIdentities") &&
                GetString(Value(item, "properties"), "principalId") is { Length: > 0 } userAssigned)
                principals[userAssigned] = resource.Id;
        }

        foreach (var assignment in assignments)
        {
            var properties = Value(assignment, "properties");
            if (!principals.TryGetValue(GetString(properties, "principalId"), out var holder) ||
                !ArmId.TryParse(GetString(properties, "scope"), out var target) || Ids.Equals(holder, target.Id))
                continue;
            var role = roleNames.GetValueOrDefault(GetString(properties, "roleDefinitionId").Split('/')[^1]);
            connections.Add(new Connection(holder, target.Id, ConnectionKind.Access,
                string.IsNullOrWhiteSpace(role) ? "Role assignment" : role, EvidenceSource.Azure,
                "Microsoft.Authorization/roleAssignments/" + GetString(assignment, "name")));
        }
    }

    private static void Walk(JsonElement value, TopologyResource owner, string path,
        Dictionary<string, TopologyResource> resources, List<Connection> connections)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (TryResource(value, TagFilter.None, out var child) && Value(value, "name").ValueKind == JsonValueKind.String &&
                    child.Id.StartsWith(owner.Id + "/", StringComparison.OrdinalIgnoreCase))
                {
                    if (!resources.TryGetValue(child.Id, out var existing))
                        resources[child.Id] = child with { Location = child.Location.Length == 0 ? owner.Location : child.Location };
                    owner = existing ?? resources[child.Id];
                    Walk(Value(value, "properties"), owner, "properties", resources, connections);
                    return;
                }

                foreach (var property in value.EnumerateObject())
                {
                    if (path.Equals("identity.userAssignedIdentities", StringComparison.OrdinalIgnoreCase))
                        AddReference(owner, property.Name, path, connections);
                    else if (!SensitiveContainer(property.Name))
                        Walk(property.Value, owner, path + "." + property.Name, resources, connections);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    Walk(item, owner, path + "[]", resources, connections);
                break;
            case JsonValueKind.String:
                AddReference(owner, value.GetString()!, path, connections);
                break;
        }
    }

    private static bool SensitiveContainer(string name) =>
        name.Equals("tags", StringComparison.OrdinalIgnoreCase) ||
        new[] { "password", "secret", "connectionString", "credential", "appSettings", "environmentVariables", "token" }
            .Any(fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static void AddReference(TopologyResource from, string value, string path, List<Connection> connections)
    {
        if (!ArmId.TryParse(value, out var to) || Ids.Equals(from.Id, to.Id) || Ids.Equals(from.ParentId, to.Id) ||
            // These collections are reverse references from network objects to their consumers.
            path.StartsWith("properties.ipConfigurations[]", StringComparison.OrdinalIgnoreCase) &&
                from.Type.EndsWith("/subnets", StringComparison.OrdinalIgnoreCase))
            return;

        var key = path.ToLowerInvariant();
        var diagnostics = Ids.Equals(from.Type, "Microsoft.Insights/diagnosticSettings");
        var (kind, channel) = key switch
        {
            "properties.workspaceresourceid"
                when from.Type.Equals("Microsoft.Insights/components", StringComparison.OrdinalIgnoreCase)
                => (ConnectionKind.DataFlow, "Application telemetry → Log Analytics"),
            "properties.workspaceid" when diagnostics => (ConnectionKind.DataFlow, "Diagnostic logs → Log Analytics"),
            "properties.storageaccountid" when diagnostics => (ConnectionKind.DataFlow, "Diagnostic logs → Azure Storage"),
            "properties.eventhubauthorizationruleid" when diagnostics
                => (ConnectionKind.Dependency, "Diagnostic Event Hubs authorization rule"),
            "properties.servicebusruleid" when diagnostics
                => (ConnectionKind.Dependency, "Diagnostic messaging authorization rule"),
            "properties.marketplacepartnerid" when diagnostics => (ConnectionKind.DataFlow, "Diagnostic logs → Marketplace partner"),
            "properties.roledefinitionid" when Ids.Equals(from.Type, RoleAssignments)
                => (ConnectionKind.Dependency, "Assigned role definition"),
            "properties.policydefinitionid" when Ids.Equals(from.Type, "Microsoft.Authorization/policyAssignments")
                => (ConnectionKind.Dependency, "Assigned policy definition"),
            "properties.linkeddomains[]" => (ConnectionKind.Dependency, "Linked email domain"),
            "properties.serverfarmid" => (ConnectionKind.Dependency, "App Service hosting"),
            "properties.environmentid" or "properties.managedenvironmentid" => (ConnectionKind.Dependency, "Container Apps hosting"),
            "identity.userassignedidentities" => (ConnectionKind.Dependency, "Managed identity"),
            "properties.remotevirtualnetwork.id" => (ConnectionKind.DataFlow, "VNet peering"),
            "properties.subnet.id" or "properties.virtualnetworksubnetid" => (ConnectionKind.Dependency, "Subnet attachment"),
            "properties.networksecuritygroup.id" => (ConnectionKind.Dependency, "Network security policy"),
            "properties.routetable.id" => (ConnectionKind.Dependency, "Route table"),
            "properties.storageprofile.osdisk.manageddisk.id" or "properties.storageprofile.datadisks[].manageddisk.id"
                => (ConnectionKind.Dependency, "Managed disk attachment"),
            _ when key.Contains(".networkinterfaces[].id") => (ConnectionKind.Dependency, "Network interface attachment"),
            _ when key.Contains(".privatelinkserviceid") => (ConnectionKind.DataFlow, "Private Link"),
            _ when key.EndsWith(".subnet.id") => (ConnectionKind.Dependency, "Subnet attachment"),
            _ when key.Contains(".actiongroup") && to.Type.Equals("Microsoft.Insights/actionGroups", StringComparison.OrdinalIgnoreCase)
                => (ConnectionKind.DataFlow, "Alert notification"),
            _ when key.EndsWith(".dependson[]") => (ConnectionKind.Dependency, "Explicit dependency"),
            _ => (ConnectionKind.Reference, "ARM resource reference")
        };
        connections.Add(new Connection(from.Id, to.Id, kind, channel, EvidenceSource.Azure, path));
    }

    private static bool TryResource(JsonElement item, TagFilter tags, out TopologyResource resource)
    {
        if (!ArmId.TryParse(GetString(item, "id"), out resource))
            return false;
        resource = resource with
        {
            Location = GetString(item, "location"),
            // Resource Graph reports an absent kind or SKU as an empty string.
            Kind = GetString(item, "kind") is { Length: > 0 } kind ? kind : null,
            Sku = GetString(Value(item, "sku"), "name") is { Length: > 0 } sku ? sku : null,
            Tags = TagSet.From(Value(item, "tags"), tags)
        };
        return true;
    }

    private static string GetString(JsonElement item, string property) =>
        Value(item, property) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    private static JsonElement Value(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) ? value : default;

    // Remembers the first sign-in failure of a capture and refuses later reads at once, instead of asking Azure CLI
    // for a token it can't get again for every resource.
    private sealed class SignInGuard(ReadAzureCli inner)
    {
        private AzureSignInException? failure;

        public AzureSignInException? Failure => Volatile.Read(ref failure);

        public void Reset() => Interlocked.Exchange(ref failure, null);

        public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
        {
            if (Failure is { } earlier)
                throw earlier;
            try
            {
                return await inner(cancellationToken, arguments);
            }
            catch (AzureSignInException error)
            {
                Interlocked.CompareExchange(ref failure, error, null);
                throw;
            }
        }
    }
}
