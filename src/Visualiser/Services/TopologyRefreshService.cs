using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AzureArchitecture.Collector;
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
    // Words and names that appear in the documentation, for checking which resources it mentions.
    public DocumentTerms Terms { get; init; } = DocumentTerms.Empty;
}

public sealed record TimelineEntry(SnapshotHistoryEntry Entry, ChangeSummary? SincePrevious);

internal delegate Task<AzureSnapshot> CaptureAzureSnapshot(CancellationToken cancellationToken);

internal sealed class TopologyRefreshService : BackgroundService
{
    private const int TimelineLength = 30;
    private readonly OpenAiTopologyExtractor analyser;
    private readonly CaptureAzureSnapshot capture;
    private readonly bool autoAnalyse;
    private readonly int historyLimit;
    private readonly int analysisParallelism;
    private readonly TimeSpan interval;
    private readonly ILogger<TopologyRefreshService> logger;
    // The last failure logged for each source that is read on every poll, so a lasting failure is logged once.
    private string? snapshotFailure;
    private string? documentsFailure;
    private string? loopFailure;
    private readonly object sync = new();
    private readonly SemaphoreSlim readGate = new(1);
    private readonly AnalysisCache cache;
    private readonly Dictionary<string, AzureSnapshot> baselines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Newer, string Older), ChangeSummary> summaries = new();
    private (DateTime Timestamp, long Size)? snapshotStamp;
    private string? documentStamp;
    private bool retryDocuments;
    private (ArchitectureDocument[] Documents, string? Notice, string Hash, DocumentTerms Terms) documentCache = ([], null, "", DocumentTerms.Empty);
    private (AzureSnapshot? Snapshot, string Hash)? catalog;
    private SourceData? input;
    private string? attempted;
    private MapState current = MapState.Empty;

    public TopologyRefreshService(IConfiguration configuration, IWebHostEnvironment environment,
        OpenAiTopologyExtractor analyser, CaptureAzureSnapshot capture, ILogger<TopologyRefreshService> logger)
    {
        this.analyser = analyser;
        this.logger = logger;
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
            : Path.GetFullPath(cachePath, basePath), logger);
        autoAnalyse = configuration.GetValue("Architecture:AutoAnalyse", false);
        historyLimit = Math.Clamp(configuration.GetValue("Architecture:HistoryLimit", 100), 0, 10_000);
        analysisParallelism = Math.Clamp(configuration.GetValue("OpenAI:Parallelism", 3), 1, 8);
        interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Architecture:RefreshSeconds", 3), 1, 300));
    }

    public string SnapshotPath { get; }
    public string DocumentationPath { get; }
    public bool ApiConfigured => analyser.Configured;
    public string AnalysisHint => analyser.ConfigurationHint;
    public MapState Current => Volatile.Read(ref current);

    // The refresh loop failed on its last run with an error it doesn't expect, such as a broken file system.
    public bool RefreshFailing => Volatile.Read(ref loopFailure) is not null;

    // The last Refresh Azure ended in an error rather than a new snapshot. Cancelling it doesn't count.
    public bool LastCaptureFailed { get; private set; }

    // Raised after the state changes. Handlers run on the thread that changed it and must not block.
    public event Action? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        Task analysis = Task.CompletedTask;
        do
        {
            // An exception that left this loop would stop the background service, and with it the whole web host.
            try
            {
                await RefreshAsync(stoppingToken);
                if (autoAnalyse && analysis.IsCompleted)
                    analysis = AnalyseAsync(automatic: true, stoppingToken);
                loopFailure = null;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                if (IsNewFailure(ref loopFailure, error))
                    logger.LogError(error, "Refreshing the snapshot and documentation failed. Trying again every {Interval}.", interval);
            }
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
            logger.LogWarning(error, "The archived capture {Name} could not be read.", name);
            return null;
        }
    }

    // The newest archived captures, each with what changed since the capture before it. Summaries are kept,
    // because archived captures never change.
    public async Task<TimelineEntry[]> LoadTimelineAsync(CancellationToken cancellationToken)
    {
        var entries = Current.History.Take(TimelineLength + 1).ToArray();
        var timeline = new List<TimelineEntry>();
        for (var index = 0; index < Math.Min(entries.Length, TimelineLength); index++)
        {
            ChangeSummary? summary = null;
            if (index + 1 < entries.Length)
            {
                var key = (entries[index].Name, entries[index + 1].Name);
                if (!summaries.TryGetValue(key, out var known) &&
                    await LoadHistoryAsync(key.Item2, cancellationToken) is { } older &&
                    await LoadHistoryAsync(key.Item1, cancellationToken) is { } newer)
                    known = summaries.GetOrAdd(key, SnapshotDiff.Compare(older, newer).Summary);
                summary = known;
            }
            timeline.Add(new TimelineEntry(entries[index], summary));
        }
        return timeline.ToArray();
    }

    private void Notify() => Changed?.Invoke();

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
            snapshotFailure = null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            snapshotNotice = "The snapshot could not be read. Check its schema and file permissions.";
            if (IsNewFailure(ref snapshotFailure, error))
                logger.LogWarning(error, "The snapshot at {Path} could not be read. It is read again on every refresh.", SnapshotPath);
        }

        // Reuse unchanged documents after a successful read, but try again after a transient failure.
        try
        {
            var stamp = ArchitectureDocumentReader.Stamp(DocumentationPath);
            if (retryDocuments || stamp != documentStamp)
            {
                var (documents, notice, retryRequired) = await ArchitectureDocumentReader.ReadAsync(DocumentationPath, cancellationToken);
                if (!documentCache.Documents.SequenceEqual(documents))
                    documentCache = (documents, notice, Hash(documents), DocumentTerms.From(documents));
                else
                    documentCache.Notice = notice;
                documentStamp = stamp;
                retryDocuments = retryRequired;
            }
            documentsFailure = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (IsNewFailure(ref documentsFailure, error))
                logger.LogWarning(error, "The documentation folder {Path} could not be read.", DocumentationPath);
            documentStamp = null;
            retryDocuments = true;
            documentCache = ([], "The documentation folder could not be read.", Hash(Array.Empty<ArchitectureDocument>()), DocumentTerms.Empty);
        }

        // The inventory is hashed once per capture rather than on every poll.
        var resources = snapshot?.Resources ?? [];
        string[] subscriptionIds = snapshot?.SubscriptionIds ?? [];
        if (catalog is not { } known || !ReferenceEquals(known.Snapshot, snapshot))
            catalog = known = (snapshot, Hash(new { analyser.Model, analyser.Endpoint, subscriptionIds, resources }));
        var next = new SourceData(Hash(known.Hash + "\n" + documentCache.Hash), resources, subscriptionIds, documentCache.Documents);

        bool changed;
        lock (sync)
        {
            var previous = input;
            input = next;
            var same = previous?.Fingerprint == next.Fingerprint;
            if (!same)
                attempted = null;
            var state = current with
            {
                Snapshot = snapshot,
                History = history,
                CaptureNotice = ReferenceEquals(snapshot, current.Snapshot) ? current.CaptureNotice : null,
                SnapshotNotice = snapshotNotice,
                DocumentationNotice = documentCache.Notice,
                Documents = same && current.Documents.Length == next.Documents.Length ? current.Documents : next.Documents.Select(d => d.Name).ToArray(),
                Terms = documentCache.Terms,
                Documentation = same ? current.Documentation : DocumentTopology.Empty,
                AnalysisNotice = same ? current.AnalysisNotice : null,
                Analysed = same && current.Analysed
            };
            changed = !state.Equals(current);
            if (changed)
                current = state;
        }
        if (changed)
            Notify();
    }

    public async Task RefreshAzureAsync(CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (current.Capturing || current.Analysing)
                return;
            current = current with { Capturing = true, CaptureNotice = null };
        }
        Notify();

        string? notice = null;
        // Null when cancelled, which says nothing about whether Azure can be read.
        bool? failed = false;
        try
        {
            try
            {
                var snapshot = await capture(cancellationToken);
                await SnapshotFile.PublishAsync(SnapshotPath, snapshot, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                failed = true;
                notice = "Azure refresh failed. " + error switch
                {
                    AzureSignInException or AzureCaptureTimeoutException => error.Message,
                    AzureRequestException { Transient: true } request => request.Explanation + " Try again later.",
                    AzureRequestException request => request.Explanation + " Check subscription permissions.",
                    _ => "Check Azure CLI sign-in, subscription permissions and the snapshot path."
                };
                // The collector has already logged a failed capture with its reason, so the stack trace is only for debugging.
                logger.LogDebug(error, "Azure refresh failed.");
                if (error is IOException or UnauthorizedAccessException or JsonException)
                    logger.LogWarning(error, "The new snapshot could not be saved to {Path}.", SnapshotPath);
            }
            await RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            notice = "Azure refresh cancelled.";
            failed = null;
        }
        catch (Exception error)
        {
            // Without this, the error would end the user's connection to the page.
            failed = true;
            notice = "Azure refresh failed unexpectedly. The server log has the details.";
            logger.LogError(error, "Azure refresh failed unexpectedly.");
        }
        finally
        {
            if (failed is { } outcome)
                LastCaptureFailed = outcome;
            lock (sync)
                current = current with { Capturing = false, CaptureNotice = notice };
            Notify();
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
        Notify();

        var results = new DocumentTopology[data.Documents.Length];
        var failures = new string?[data.Documents.Length];
        string? errorNotice = null;
        try
        {
            // Documents are analysed a few at a time. Unchanged documents are answered from the saved cache,
            // including after a restart, and results are merged in document order whatever order they finish in.
            // A document that fails doesn't stop the others: their results are kept and the failure is reported.
            await Parallel.ForEachAsync(Enumerable.Range(0, data.Documents.Length),
                new ParallelOptions { MaxDegreeOfParallelism = analysisParallelism, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    var document = data.Documents[index];
                    try
                    {
                        results[index] = await analyser.AnalyseAsync(document, data.Resources, data.SubscriptionIds, cache, token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested && error is OperationCanceledException or
                        HttpRequestException or InvalidOperationException or JsonException or KeyNotFoundException)
                    {
                        failures[index] = error switch
                        {
                            InvalidOperationException when error.Message.StartsWith("OpenAI ", StringComparison.Ordinal) => error.Message,
                            InvalidOperationException when !analyser.Configured => analyser.ConfigurationHint,
                            OperationCanceledException => $"OpenAI didn't answer in time for {document.Name}.",
                            _ => $"OpenAI analysis of {document.Name} failed. Check API connectivity and model configuration."
                        };
                        logger.LogWarning(error, "Documentation analysis of {Document} failed: {Notice}", document.Name, failures[index]);
                    }
                });
            var failed = failures.OfType<string>().ToArray();
            if (failed.Length > 0)
                errorNotice = failed.Length == 1 ? failed[0]
                    : $"Analysis failed for {failed.Length} of {failures.Length} documents. {failed[0]} The server log lists every failure.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            errorNotice = "Analysis cancelled.";
        }
        catch (Exception error)
        {
            errorNotice = "OpenAI analysis failed unexpectedly. The server log has the details.";
            logger.LogError(error, "Documentation analysis failed unexpectedly.");
        }
        finally
        {
            lock (sync)
            {
                current = current with { Analysing = false };
                if (input?.Fingerprint == data.Fingerprint)
                    current = current with
                    {
                        Documentation = DocumentTopology.Merge(results.Where(result => result is not null)),
                        AnalysisNotice = errorNotice, Analysed = errorNotice is null
                    };
            }
            Notify();
        }
    }

    // Records a failure and says whether it differs from the one recorded before.
    private static bool IsNewFailure(ref string? last, Exception error)
    {
        var key = error.GetType().FullName + ": " + error.Message;
        if (key == last)
            return false;
        last = key;
        return true;
    }

    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    private sealed record SourceData(string Fingerprint, TopologyResource[] Resources, string[] SubscriptionIds,
        ArchitectureDocument[] Documents);
}

// The distinct words in the documentation, compared without case. Resource names are matched as whole words,
// so "orders" does not match "orders-api".
internal sealed class DocumentTerms
{
    private readonly HashSet<string> terms;

    private DocumentTerms(HashSet<string> terms) => this.terms = terms;

    public static DocumentTerms Empty { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public bool Mentions(string name) => name.Length > 0 && terms.Contains(name);

    public static DocumentTerms From(IEnumerable<ArchitectureDocument> documents)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var word = new StringBuilder();
        void Flush()
        {
            var value = word.ToString().Trim('.', '-', '_');
            if (value.Length > 0)
            {
                terms.Add(value);
                foreach (var part in value.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    terms.Add(part);
            }
            word.Clear();
        }

        foreach (var document in documents)
        {
            foreach (var character in document.Text)
            {
                if (char.IsLetterOrDigit(character) || character is '-' or '_' or '.')
                    word.Append(character);
                else
                    Flush();
            }
            Flush();
        }
        return new DocumentTerms(terms);
    }
}
