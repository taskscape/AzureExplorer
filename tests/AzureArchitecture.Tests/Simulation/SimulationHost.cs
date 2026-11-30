using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AzureArchitecture.Tests.Simulation;

internal sealed class SimulationHost(WebApplication app, TemporaryDirectory directory) : IAsyncDisposable
{
    public string Address => app.Urls.Single();
    public TopologyRefreshService RefreshService => app.Services.GetRequiredService<TopologyRefreshService>();
    public DocumentAnalysisReplay OpenAi => app.Services.GetRequiredService<DocumentAnalysisReplay>();

    public static async Task<SimulationHost> StartAsync(int port, CancellationToken cancellationToken,
        bool includeSnapshot = true, bool autoAnalyse = true, bool seedHistory = false,
        IEnumerable<string>? arguments = null, Action<WebApplicationBuilder>? configure = null)
    {
        var directory = new TemporaryDirectory();
        WebApplication? app = null;
        try
        {
            var azure = new AzureCliReplay { Options = new() { Costs = true, ChangeDays = 7, TelemetryDays = 7 } };
            var snapshotPath = Path.Combine(directory.Path, "snapshot.json");
            var docsPath = Path.Combine(directory.Path, "documentation");
            CopyDocumentation(docsPath);
            if (includeSnapshot)
            {
                var snapshot = await azure.CaptureAsync(cancellationToken);
                if (seedHistory)
                    await SnapshotHistory.ArchiveAsync(snapshotPath, EarlierCapture(snapshot), 100, cancellationToken);
                await SnapshotFile.PublishAsync(snapshotPath, snapshot, cancellationToken);
            }

            app = VisualiserApplication.Build([
                "--contentRoot", VisualiserContentRoot(), "--urls", $"http://127.0.0.1:{port}",
                "--Architecture:SnapshotPath", snapshotPath, "--Architecture:DocumentationPath", docsPath,
                "--Architecture:AnalysisCachePath", Path.Combine(directory.Path, "analysis-cache"),
                "--Architecture:AutoAnalyse", autoAnalyse ? "true" : "false", "--Architecture:RefreshSeconds", "1",
                .. arguments ?? []
            ], builder =>
            {
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                builder.Services.Replace(ServiceDescriptor.Singleton<CaptureAzureSnapshot>(azure.CaptureAsync));
                builder.Services.AddSingleton<DocumentAnalysisReplay>();
                builder.Services.AddSingleton(provider => new HttpClient(provider.GetRequiredService<DocumentAnalysisReplay>(), disposeHandler: false));
                builder.Services.Replace(ServiceDescriptor.Transient(provider => provider.GetRequiredService<DocumentAnalysisReplay>()
                    .CreateExtractor(provider.GetRequiredService<HttpClient>(), builder.Configuration)));
                configure?.Invoke(builder);
            });
            await app.StartAsync(cancellationToken);
            var host = new SimulationHost(app, directory);
            if (autoAnalyse)
                await host.WaitForAnalysisAsync(cancellationToken);
            return host;
        }
        catch
        {
            if (app is not null)
                await app.DisposeAsync();
            directory.Dispose();
            throw;
        }
    }

    public Task WaitForShutdownAsync() => app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await app.StopAsync();
        }
        finally
        {
            try { await app.DisposeAsync(); }
            finally { directory.Dispose(); }
        }
    }

    private async Task WaitForAnalysisAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (RefreshService.Current is { Analysed: false } state)
        {
            if (state.AnalysisNotice is { } error)
                throw new InvalidOperationException($"Simulated document analysis failed: {error}");
            await Task.Delay(50, timeout.Token);
        }
    }

    // A capture from the day before: the App Service plan ran a smaller SKU, the SQL server accepted public
    // traffic, the private endpoint did not exist yet, and a Redis cache that has since been deleted served the API.
    // Defender for Cloud had not yet assessed the SQL server, and asked for private link on the cache.
    internal static AzureSnapshot EarlierCapture(AzureSnapshot current)
    {
        var plan = current.Resources.Single(resource => resource.Name == "asp-northstar-commerce");
        var api = current.Resources.Single(resource => resource.Name == "order-routing-api");
        var endpoint = current.Resources.Single(resource => resource.Name == "pe-fulfillment-sql");
        var cache = new TopologyResource(plan.Id.Replace("Microsoft.Web/serverfarms/asp-northstar-commerce", "Microsoft.Cache/redis/legacy-orders-cache"),
            "legacy-orders-cache", "Microsoft.Cache/redis", plan.Group, "westeurope", null, null, "Standard",
            Settings: new SettingSet([new("publicNetworkAccess", "Enabled")]));
        return current with
        {
            CapturedAt = current.CapturedAt.AddDays(-1),
            Resources = [.. current.Resources.Where(resource => resource.Id != endpoint.Id && !resource.Id.StartsWith(endpoint.Id + "/", StringComparison.OrdinalIgnoreCase))
                .Select(resource => resource.Name switch
                {
                    "asp-northstar-commerce" => resource with { Sku = "P1v2" },
                    "sql-northstar-fulfillment" => resource with
                    {
                        Settings = new SettingSet([new("minimumTlsVersion", "1.2"), new("publicNetworkAccess", "Enabled")])
                    },
                    _ => resource
                }), cache],
            Connections = [.. current.Connections.Where(link => link.From != endpoint.Id && link.To != endpoint.Id),
                new Connection(api.Id, cache.Id, ConnectionKind.Dependency, "Session cache", EvidenceSource.Azure, "properties.cache")],
            Recommendations = current.Recommendations is null ? null :
                [.. current.Recommendations.Where(item => !item.Title.StartsWith("SQL servers", StringComparison.Ordinal)),
                    new AzureRecommendation(cache.Id, RecommendationSource.Defender, "Security", FindingSeverity.Medium, "Azure Cache for Redis should use private link")]
        };
    }

    private static void CopyDocumentation(string destination)
    {
        var source = Path.Combine(FixtureFiles.Root, "Documentation");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static string VisualiserContentRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var project = Path.Combine(directory.FullName, "src", "Visualiser");
            if (File.Exists(Path.Combine(project, "AzureArchitecture.Visualiser.csproj")))
                return project;
        }
        throw new DirectoryNotFoundException("Run the simulation from a build inside the AzureArchitecture solution.");
    }
}
