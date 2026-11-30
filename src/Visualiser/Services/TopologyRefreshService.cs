using System.Security.Cryptography;
using System.Text.Json;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Services;

internal sealed record MapState(
    AzureSnapshot? Snapshot, DocumentTopology Documentation, string[] Documents, string? SnapshotNotice,
    string? DocumentationNotice, string? AnalysisNotice, bool Analysing, bool Analysed)
{
    public static MapState Empty { get; } = new(null, DocumentTopology.Empty, [], null, null, null, false, false);
    public bool Capturing { get; init; }
    public string? CaptureNotice { get; init; }
    public SnapshotHistoryEntry[] History { get; init; } = [];
}

internal delegate Task<AzureSnapshot> CaptureAzureSnapshot(CancellationToken cancellationToken);

internal sealed class TopologyRefreshService : BackgroundService
{
    private readonly OpenAiTopologyExtractor analyser;
    private readonly CaptureAzureSnapshot capture;
    private readonly bool autoAnalyse;
    private readonly int historyLimit;
    private readonly TimeSpan interval;
    private readonly object sync = new();
    private readonly SemaphoreSlim readGate = new(1);
    private readonly AnalysisCache cache;
    private readonly Dictionary<string, AzureSnapshot> baselines = new(StringComparer.Ordinal);
    private (DateTime Timestamp, long Size)? snapshotStamp;
    private SourceData? input;
    private string? attempted;
    private MapState current = MapState.Empty;

    public TopologyRefreshService(IConfiguration configuration, IWebHostEnvironment environment,
        OpenAiTopologyExtractor analyser, CaptureAzureSnapshot capture)
    {
        this.analyser = analyser;
        this.capture = capture;
        var repository = new DirectoryInfo(environment.ContentRootPath);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "AzureArchitecture.sln")))
            repository = repository.Parent;

        var basePath = repository?.FullName ?? environment.ContentRootPath;
        SnapshotPath = Path.GetFullPath(configuration["Architecture:SnapshotPath"] ?? "data/snapshot.json", basePath);
        DocumentationPath = Path.GetFullPath(configuration["Architecture:DocumentationPath"] ?? "data/documentation", basePath);
        // Default beside the snapshot, so a host that relocates its data keeps saved analysis with it.
        var cachePath = configuration["Architecture:AnalysisCachePath"];
        cache = new AnalysisCache(string.IsNullOrWhiteSpace(cachePath)
            ? Path.Combine(Path.GetDirectoryName(SnapshotPath)!, "analysis-cache")
            : Path.GetFullPath(cachePath, basePath));
        autoAnalyse = configuration.GetValue("Architecture:AutoAnalyse", false);
        historyLimit = Math.Clamp(configuration.GetValue("Architecture:HistoryLimit", 100), 0, 10_000);
        interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Architecture:RefreshSeconds", 3), 1, 300));
    }

    public string SnapshotPath { get; }
    public string DocumentationPath { get; }
    public bool ApiConfigured => analyser.Configured;
    public string AnalysisHint => analyser.ConfigurationHint;
    public MapState Current => Volatile.Read(ref current);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        Task analysis = Task.CompletedTask;
        do
        {
            await RefreshAsync(stoppingToken);
            if (autoAnalyse && analysis.IsCompleted)
                analysis = AnalyseAsync(automatic: true, stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Loads an archived capture for comparison. Archived files never change, so each is read once.
    public async Task<AzureSnapshot?> LoadHistoryAsync(string name, CancellationToken cancellationToken)
    {
        lock (baselines)
        {
            if (baselines.TryGetValue(name, out var cached))
                return cached;
        }
        try
        {
            var snapshot = await SnapshotHistory.ReadAsync(SnapshotPath, name, cancellationToken);
            lock (baselines)
            {
                if (baselines.Count >= 16)
                    baselines.Clear();
                baselines[name] = snapshot;
            }
            return snapshot;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await readGate.WaitAsync(cancellationToken);
        try
        {
            await ReadSourcesAsync(cancellationToken);
        }
        finally
        {
            readGate.Release();
        }
    }

    private async Task ReadSourcesAsync(CancellationToken cancellationToken)
    {
        var snapshot = Current.Snapshot;
        var history = Current.History;
        string? snapshotNotice = null;
        string? documentNotice = null;
        ArchitectureDocument[] documents = [];
        try
        {
            var file = new FileInfo(SnapshotPath);
            if (!file.Exists)
            {
                snapshotStamp = null;
                snapshotNotice = "Waiting for the collector to publish a snapshot.";
            }
            else if (snapshotStamp != (file.LastWriteTimeUtc, file.Length))
            {
                snapshot = await SnapshotFile.ReadAsync(SnapshotPath, cancellationToken);
                snapshotStamp = (file.LastWriteTimeUtc, file.Length);
                // Archive here as well as in the collector, so any publisher's captures are kept for comparison.
                await SnapshotHistory.ArchiveAsync(SnapshotPath, snapshot, historyLimit, cancellationToken);
                history = SnapshotHistory.List(SnapshotPath);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            snapshotNotice = "The snapshot could not be read. Check its schema and file permissions.";
        }

        try
        {
            (documents, documentNotice) = await ArchitectureDocumentReader.ReadAsync(DocumentationPath, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            documentNotice = "The documentation folder could not be read.";
        }

        var resources = snapshot?.Resources ?? [];
        string[] subscriptionIds = snapshot?.SubscriptionIds ?? [];
        var catalogHash = Hash(new { analyser.Model, analyser.Endpoint, subscriptionIds, resources });
        var next = new SourceData(Hash(new { catalogHash, documents }), resources, subscriptionIds, documents);
        lock (sync)
        {
            var previous = input;
            input = next;
            var same = previous?.Fingerprint == next.Fingerprint;
            if (!same)
                attempted = null;
            current = current with
            {
                Snapshot = snapshot,
                History = history,
                CaptureNotice = ReferenceEquals(snapshot, current.Snapshot) ? current.CaptureNotice : null,
                SnapshotNotice = snapshotNotice,
                DocumentationNotice = documentNotice,
                Documents = documents.Select(d => d.Name).ToArray(),
                Documentation = same ? current.Documentation : DocumentTopology.Empty,
                AnalysisNotice = same ? current.AnalysisNotice : null,
                Analysed = same && current.Analysed
            };
        }
    }

    public async Task RefreshAzureAsync(CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (current.Capturing || current.Analysing)
                return;
            current = current with { Capturing = true, CaptureNotice = null };
        }

        string? notice = null;
        try
        {
            try
            {
                var snapshot = await capture(cancellationToken);
                await SnapshotFile.PublishAsync(SnapshotPath, snapshot, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                notice = "Azure refresh failed. Check Azure CLI sign-in, subscription permissions and the snapshot path.";
            }
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            notice = "Azure refresh cancelled.";
        }
        finally
        {
            lock (sync)
                current = current with { Capturing = false, CaptureNotice = notice };
        }
    }

    public Task AnalyseDocumentsAsync(CancellationToken cancellationToken) => AnalyseAsync(automatic: false, cancellationToken);

    private async Task AnalyseAsync(bool automatic, CancellationToken cancellationToken)
    {
        SourceData data;
        lock (sync)
        {
            if (input is null || current.Capturing || current.Analysing || !ApiConfigured ||
                input.Documents.Length == 0 || automatic && attempted == input.Fingerprint)
                return;
            data = input;
            attempted = data.Fingerprint;
            current = current with { Analysing = true, AnalysisNotice = null };
        }

        var results = new List<DocumentTopology>();
        string? errorNotice = null;
        try
        {
            // Unchanged documents are answered from the saved cache, including after a restart.
            foreach (var document in data.Documents)
                results.Add(await analyser.AnalyseAsync(document, data.Resources, data.SubscriptionIds, cache, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            errorNotice = "Analysis cancelled.";
        }
        catch (OperationCanceledException)
        {
            errorNotice = "The OpenAI request timed out.";
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            errorNotice = error is InvalidOperationException && error.Message.StartsWith("OpenAI ", StringComparison.Ordinal)
                ? error.Message : "OpenAI analysis failed. Check API connectivity and model configuration.";
        }
        finally
        {
            lock (sync)
            {
                current = current with { Analysing = false };
                if (input?.Fingerprint == data.Fingerprint)
                    current = current with { Documentation = DocumentTopology.Merge(results), AnalysisNotice = errorNotice, Analysed = errorNotice is null };
            }
        }
    }

    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    private sealed record SourceData(string Fingerprint, TopologyResource[] Resources, string[] SubscriptionIds,
        ArchitectureDocument[] Documents);
}
