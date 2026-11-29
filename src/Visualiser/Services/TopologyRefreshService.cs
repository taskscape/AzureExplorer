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
}

internal delegate Task<AzureSnapshot> CaptureAzureSnapshot(CancellationToken cancellationToken);

internal sealed class TopologyRefreshService : BackgroundService
{
    private readonly OpenAiTopologyExtractor analyser;
    private readonly CaptureAzureSnapshot capture;
    private readonly bool autoAnalyse;
    private readonly TimeSpan interval;
    private readonly object sync = new();
    private readonly SemaphoreSlim readGate = new(1);
    private readonly Dictionary<string, DocumentTopology> cache = new();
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
        autoAnalyse = configuration.GetValue("Architecture:AutoAnalyse", false);
        interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Architecture:RefreshSeconds", 3), 1, 300));
    }

    public string SnapshotPath { get; }
    public string DocumentationPath { get; }
    public bool ApiConfigured => analyser.Configured;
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
                await using var stream = new FileStream(SnapshotPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var candidate = await JsonSerializer.DeserializeAsync<AzureSnapshot>(stream, AzureSnapshot.Json, cancellationToken);
                if (!Valid(candidate))
                    throw new InvalidDataException("Unsupported snapshot.");
                snapshot = candidate;
                snapshotStamp = (file.LastWriteTimeUtc, file.Length);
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
        var subscriptionId = snapshot?.SubscriptionId;
        var catalogHash = Hash(new { analyser.Model, subscriptionId, resources });
        var next = new SourceData(Hash(new { catalogHash, documents }), catalogHash, resources, subscriptionId, documents);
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

    public async Task RefreshAndAnalyseAsync(CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (current.Capturing || current.Analysing)
                return;
            current = current with { Capturing = true, CaptureNotice = null };
        }

        try
        {
            try
            {
                var snapshot = await capture(cancellationToken);
                await SnapshotFile.PublishAsync(SnapshotPath, snapshot, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                lock (sync)
                    current = current with { CaptureNotice = "Azure refresh failed. Check Azure CLI sign-in, subscription permissions and the snapshot path." };
            }
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FinishCapture("Azure refresh cancelled.");
            return;
        }
        await AnalyseAsync(automatic: false, cancellationToken);
    }

    private void FinishCapture(string notice)
    {
        lock (sync)
            current = current with { Capturing = false, CaptureNotice = notice };
    }

    private async Task AnalyseAsync(bool automatic, CancellationToken cancellationToken)
    {
        SourceData data;
        lock (sync)
        {
            if (automatic && current.Capturing)
                return;
            if (!automatic)
                current = current with { Capturing = false };
            if (input is null || current.Analysing || !ApiConfigured ||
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
            foreach (var document in data.Documents)
            {
                var hash = Hash(new { data.Catalog, document });
                if (!automatic || !cache.TryGetValue(hash, out var topology))
                {
                    topology = await analyser.AnalyseAsync(document, data.Resources, data.SubscriptionId, cancellationToken);
                    if (cache.Count >= 256)
                        cache.Clear();
                    cache[hash] = topology;
                }
                results.Add(topology);
            }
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

    private static bool Valid(AzureSnapshot? value)
    {
        if (value is not { Version: AzureSnapshot.CurrentVersion, Resources: not null, Groups: not null, Connections: not null, Notices: not null } ||
            value.CapturedAt == default || string.IsNullOrWhiteSpace(value.Subscription))
            return false;

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.Resources.All(r => r is not null && !string.IsNullOrEmpty(r.Name) && !string.IsNullOrEmpty(r.Type) &&
                r.Group is not null && r.Location is not null && !string.IsNullOrWhiteSpace(r.Id) && ids.Add(r.Id) &&
                (r.ParentId is null || r.Id.StartsWith(r.ParentId + "/", StringComparison.OrdinalIgnoreCase))) &&
            value.Groups.All(group => group is not null && !string.IsNullOrWhiteSpace(group.Name) && group.Location is not null) &&
            value.Connections.All(link => link is not null && link.From is not null && link.To is not null &&
                ids.Contains(link.From) && ids.Contains(link.To) && link.Channel is not null && link.Evidence is not null);
    }

    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    private sealed record SourceData(string Fingerprint, string Catalog, TopologyResource[] Resources, string? SubscriptionId,
        ArchitectureDocument[] Documents);
}
