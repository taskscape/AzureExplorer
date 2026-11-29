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

    public static async Task<SimulationHost> StartAsync(int port, CancellationToken cancellationToken,
        bool includeSnapshot = true, bool autoAnalyse = true)
    {
        var directory = new TemporaryDirectory();
        WebApplication? app = null;
        try
        {
            var azure = new AzureCliReplay();
            var snapshotPath = Path.Combine(directory.Path, "snapshot.json");
            var docsPath = Path.Combine(directory.Path, "documentation");
            CopyDocumentation(docsPath);
            if (includeSnapshot)
                await SnapshotFile.PublishAsync(snapshotPath, await azure.CaptureAsync(cancellationToken), cancellationToken);

            app = VisualiserApplication.Build([
                "--contentRoot", VisualiserContentRoot(), "--urls", $"http://127.0.0.1:{port}",
                "--Architecture:SnapshotPath", snapshotPath, "--Architecture:DocumentationPath", docsPath,
                "--Architecture:AnalysisCachePath", Path.Combine(directory.Path, "analysis-cache"),
                "--Architecture:AutoAnalyse", autoAnalyse ? "true" : "false", "--Architecture:RefreshSeconds", "1"
            ], builder =>
            {
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                builder.Services.Replace(ServiceDescriptor.Singleton<CaptureAzureSnapshot>(azure.CaptureAsync));
                builder.Services.AddSingleton<DocumentAnalysisReplay>();
                builder.Services.AddSingleton(provider => new HttpClient(provider.GetRequiredService<DocumentAnalysisReplay>(), disposeHandler: false));
                builder.Services.Replace(ServiceDescriptor.Transient(provider => provider.GetRequiredService<DocumentAnalysisReplay>()
                    .CreateExtractor(provider.GetRequiredService<HttpClient>(), builder.Configuration)));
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
