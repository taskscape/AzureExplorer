using System.Security.Cryptography;
using System.Text.Json;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Services;

internal sealed record MapState(
    Snapshot? Snapshot, Connection[] DocumentLinks, string[] Documents, string? SnapshotNotice,
    string? DocumentationNotice, string? AnalysisNotice, bool Analysing, bool Analysed)
{
    public static MapState Empty { get; } = new(null, [], [], null, null, null, false, false);
}

internal sealed class ArchitectureStore : BackgroundService
{
    private readonly OpenAiArchitecture analyser;
    private readonly bool autoAnalyse;
    private readonly TimeSpan interval;
    private readonly object sync = new();
    private readonly Dictionary<string, Connection[]> cache = new();
    private (DateTime Timestamp, long Size)? snapshotStamp;
    private SourceData? input;
    private string? attempted;
    private MapState current = MapState.Empty;

    public ArchitectureStore(IConfiguration configuration, IWebHostEnvironment environment, OpenAiArchitecture analyser)
    {
        this.analyser = analyser;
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
                snapshotNotice = "Waiting for the downloader to publish a snapshot.";
            }
            else if (snapshotStamp != (file.LastWriteTimeUtc, file.Length))
            {
                await using var stream = new FileStream(SnapshotPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var candidate = await JsonSerializer.DeserializeAsync<Snapshot>(stream, Snapshot.Json, cancellationToken);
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
            (documents, documentNotice) = await Documentation.ReadAsync(DocumentationPath, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            documentNotice = "The documentation folder could not be read.";
        }

        var resources = snapshot?.Resources.Where(r => !r.External).ToArray() ?? [];
        var catalog = resources.Select(resource => new { resource.Id, resource.Name, resource.Type, resource.Group, resource.ParentId });
        var catalogHash = Hash(new { analyser.Model, Resources = catalog });
        var next = new SourceData(Hash(new { catalogHash, documents }), catalogHash, resources, documents);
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
                SnapshotNotice = snapshotNotice,
                DocumentationNotice = documentNotice,
                Documents = documents.Select(d => d.Name).ToArray(),
                DocumentLinks = same ? current.DocumentLinks : [],
                AnalysisNotice = same ? current.AnalysisNotice : null,
                Analysed = same && current.Analysed
            };
        }
    }

    public async Task AnalyseAsync(bool automatic, CancellationToken cancellationToken)
    {
        SourceData data;
        lock (sync)
        {
            if (input is null || current.Analysing || !ApiConfigured || input.Resources.Length < 2 ||
                input.Documents.Length == 0 || automatic && attempted == input.Fingerprint)
                return;
            data = input;
            attempted = data.Fingerprint;
            current = current with { Analysing = true, AnalysisNotice = null };
        }

        var result = new List<Connection>();
        string? errorNotice = null;
        try
        {
            foreach (var document in data.Documents)
            {
                var hash = Hash(new { data.Catalog, document });
                if (!cache.TryGetValue(hash, out var links))
                {
                    links = await analyser.AnalyseAsync(document, data.Resources, cancellationToken);
                    if (cache.Count >= 256)
                        cache.Clear();
                    cache[hash] = links;
                }
                result.AddRange(links);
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
                    current = current with { DocumentLinks = result.ToArray(), AnalysisNotice = errorNotice, Analysed = errorNotice is null };
            }
        }
    }

    private static bool Valid(Snapshot? value)
    {
        if (value is not { Version: Snapshot.CurrentVersion, Resources: not null, Groups: not null, Connections: not null, Notices: not null } ||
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

    private sealed record SourceData(string Fingerprint, string Catalog, AzureResource[] Resources, ArchitectureDocument[] Documents);
}
