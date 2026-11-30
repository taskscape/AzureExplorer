using System.Security.Claims;
using System.Text;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components.Explorer;
using AzureArchitecture.Visualiser.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace AzureArchitecture.Visualiser.Components.Pages;

// Turns the address into a view of the current state. The index is rebuilt only when the state, documentation
// choice, tag grouping or comparison changes, and the model, which lays out the chart, on each address.
public partial class Home : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();

    [SupplyParameterFromQuery(Name = "view")] public string? ViewParameter { get; set; }
    [SupplyParameterFromQuery(Name = "group")] public string? GroupParameter { get; set; }
    [SupplyParameterFromQuery(Name = "resource")] public string? ResourceParameter { get; set; }
    [SupplyParameterFromQuery(Name = "select")] public string? SelectParameter { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? QueryParameter { get; set; }
    [SupplyParameterFromQuery(Name = "flow")] public bool? FlowParameter { get; set; }
    [SupplyParameterFromQuery(Name = "refs")] public bool? ReferencesParameter { get; set; }
    [SupplyParameterFromQuery(Name = "docs")] public bool? DocumentationParameter { get; set; }
    [SupplyParameterFromQuery(Name = "by")] public string? GroupByParameter { get; set; }
    [SupplyParameterFromQuery(Name = "compare")] public string? CompareParameter { get; set; }
    [SupplyParameterFromQuery(Name = "trace")] public string? TraceParameter { get; set; }
    [SupplyParameterFromQuery(Name = "depth")] public int? DepthParameter { get; set; }
    [SupplyParameterFromQuery(Name = "children")] public bool? ChildrenParameter { get; set; }
    [SupplyParameterFromQuery(Name = "exposed")] public bool? ExposedParameter { get; set; }
    [SupplyParameterFromQuery(Name = "gov")] public bool? GovernanceParameter { get; set; }
    [SupplyParameterFromQuery(Name = "all")] public bool? AllParameter { get; set; }
    [Inject] private IConfiguration Configuration { get; set; } = null!;
    [SupplyParameterFromQuery(Name = "type")] public string? TypeParameter { get; set; }
    [SupplyParameterFromQuery(Name = "location")] public string? LocationParameter { get; set; }
    [SupplyParameterFromQuery(Name = "sub")] public string? SubscriptionParameter { get; set; }
    [SupplyParameterFromQuery(Name = "source")] public string? SourceParameter { get; set; }
    [SupplyParameterFromQuery(Name = "sort")] public string? SortParameter { get; set; }
    [SupplyParameterFromQuery(Name = "desc")] public bool? DescendingParameter { get; set; }

    private ExplorerNavigator navigator = null!;
    private ExplorerOptions options = new();
    private TopologyIndex? index;
    private object? indexKey;
    private ExplorerModel? model;
    private ClaimsPrincipal user = new(new ClaimsIdentity());
    private int cardLimit = ExplorerModel.DefaultCardLimit;
    private string searchText = "";
    private CancellationTokenSource? searchDelay;
    private string? baselineName;
    private AzureSnapshot? baseline;
    private (AzureSnapshot Snapshot, string Fingerprint)? currentFingerprint;
    private TimelineEntry[]? timeline;
    private SnapshotHistoryEntry[]? timelineFor;

    private ExplorerModel Model => model!;
    private TopologyIndex Index => Model.Index;
    private MapState State => Index.State;
    private bool Busy => State.Capturing || State.Analysing;
    private string RefreshLabel => State.Capturing ? "Refreshing Azure…" : "Refresh Azure";
    private string AnalyseLabel => State.Analysing ? "Analysing documents…" : "Analyse documents";
    private string SnapshotStatus => State.Capturing ? "Refreshing Azure" : State.Snapshot is null ? "Waiting for snapshot"
        : State.SnapshotNotice is null ? "Watching snapshot" : "Showing last capture";

    private string DocumentationStatus => State.Analysing ? "Extracting groups, resources and relationships with OpenAI…"
        : State.Documents.Length == 0 ? "Add architecture files to the configured documentation folder."
        : !TopologyService.ApiConfigured ? TopologyService.AnalysisHint
        : State.Analysed ? $"{State.Documentation.Groups.Length} external group(s), " +
            $"{State.Documentation.Resources.Length} external resource(s) and {State.Documentation.Links.Length} relationship(s) " +
            (Index.ShowDocumentation ? "in the current map." : "available when documentation is shown.")
        : "Analyse the current files to add documented topology.";

    protected override void OnInitialized()
    {
        navigator = new ExplorerNavigator(Navigation, CancelSearch);
        cardLimit = Math.Max(0, Configuration.GetValue("Architecture:MapCardLimit", ExplorerModel.DefaultCardLimit));
        TopologyService.Changed += OnServiceChanged;
    }

    // Refreshing Azure and analysing documents act with the server's identity, so sign-in can keep them to operators.
    protected override async Task OnInitializedAsync() => user = (await Authentication.GetAuthenticationStateAsync()).User;

    private bool CanOperate => Access.CanOperate(user);

    private string OperatorHint => $"Needs the {Access.OperatorRole} role";

    private void SignOut() => Navigation.NavigateTo(TopologyAccess.SignOutPath, forceLoad: true);

    protected override async Task OnParametersSetAsync()
    {
        options = new ExplorerOptions
        {
            View = ExplorerOptions.ParseView(ViewParameter),
            Group = Blank(GroupParameter),
            Resource = Blank(ResourceParameter),
            Selection = Blank(SelectParameter),
            Query = QueryParameter ?? "",
            FlowOnly = FlowParameter == true,
            ShowReferences = ReferencesParameter == true,
            ShowDocumentation = DocumentationParameter != false,
            GroupBy = Blank(GroupByParameter),
            Compare = Blank(CompareParameter),
            Trace = ExplorerOptions.ParseTrace(TraceParameter),
            Depth = DepthParameter is >= 1 and <= 20 ? DepthParameter : null,
            ShowChildren = ChildrenParameter == true,
            ExposedOnly = ExposedParameter == true,
            ShowGovernance = GovernanceParameter == true,
            ShowAll = AllParameter == true,
            TypeFilter = Blank(TypeParameter),
            LocationFilter = Blank(LocationParameter),
            SubscriptionFilter = Blank(SubscriptionParameter),
            SourceFilter = Blank(SourceParameter),
            Sort = ExplorerOptions.ParseSort(SortParameter),
            Descending = DescendingParameter == true
        };
        if (searchDelay is null)
            searchText = options.Query;
        await RefreshAsync();
        // An address that opens Changes without a comparison compares with the newest different capture.
        if (Model.View == ExplorerView.Changes && options.Compare is null && DefaultBaseline() is { } fallback)
            navigator.Set("compare", fallback, replace: true);
    }

    // The service raises Changed on its own thread, so the page refreshes on the renderer's.
    private void OnServiceChanged() => _ = InvokeAsync(async () =>
    {
        await RefreshAsync();
        StateHasChanged();
    });

    private async Task RefreshAsync()
    {
        var state = TopologyService.Current;
        if (!string.Equals(options.Compare, baselineName, StringComparison.Ordinal))
        {
            baselineName = options.Compare;
            baseline = options.Compare is null ? null : await TopologyService.LoadHistoryAsync(options.Compare, lifetime.Token);
        }
        var key = (state, options.ShowDocumentation, options.GroupBy, baseline);
        if (index is null || !Equals(indexKey, key))
        {
            index = new TopologyIndex(state, options.ShowDocumentation, options.GroupBy, baseline);
            indexKey = key;
        }
        model = new ExplorerModel(index, options, model, cardLimit);

        if (model.View == ExplorerView.Changes && !ReferenceEquals(timelineFor, state.History))
        {
            timelineFor = state.History;
            timeline = null;
            _ = LoadTimelineAsync(state.History);
        }
    }

    private async Task LoadTimelineAsync(SnapshotHistoryEntry[] history)
    {
        try
        {
            var result = await TopologyService.LoadTimelineAsync(lifetime.Token);
            if (ReferenceEquals(timelineFor, history))
            {
                timeline = result;
                StateHasChanged();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The newest earlier capture whose topology differs from the current one.
    private string? DefaultBaseline() => State.Snapshot is { } snapshot && CurrentFingerprint() is { } current
        ? State.History.FirstOrDefault(entry => entry.CapturedAt <= snapshot.CapturedAt && entry.Fingerprint != current)?.Name
        : null;

    private string? CurrentFingerprint()
    {
        if (State.Snapshot is not { } snapshot)
            return null;
        if (currentFingerprint is not { } known || !ReferenceEquals(known.Snapshot, snapshot))
            currentFingerprint = known = (snapshot, SnapshotHistory.Fingerprint(snapshot));
        return known.Fingerprint;
    }

    // Checked here as well as on the buttons, because a disabled button doesn't stop a crafted event.
    private Task RefreshAzure() => CanOperate ? TopologyService.RefreshAzureAsync(lifetime.Token) : Task.CompletedTask;

    private Task AnalyseDocuments() => CanOperate ? TopologyService.AnalyseDocumentsAsync(lifetime.Token) : Task.CompletedTask;

    private void CancelSearch()
    {
        searchDelay?.Cancel();
        searchDelay = null;
    }

    private void SetDocumentation(bool visible) => navigator.Set("docs", visible ? null : "false");
    private void SetFlag(string name, ChangeEventArgs args) => navigator.Set(name, args.Value is true ? "true" : null);
    private void SetCompare(ChangeEventArgs args) => navigator.Set("compare", Blank(args.Value as string));

    private void SetGroupBy(ChangeEventArgs args) => navigator.Navigate(new Dictionary<string, object?>
    {
        ["by"] = Blank(args.Value as string), ["group"] = null, ["resource"] = null, ["select"] = null, ["trace"] = null
    });

    // Typing updates the box at once. The address, and with it the chart, follows after a short pause.
    private async Task OnSearchInput(ChangeEventArgs args)
    {
        searchText = args.Value as string ?? "";
        searchDelay?.Cancel();
        var delay = searchDelay = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, delay.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        searchDelay = null;
        navigator.Set("q", searchText.Length == 0 ? null : searchText, replace: true);
    }

    private async Task ExportAsync(string format)
    {
        var stem = "azure-topology-" + Slug(Model.Title);
        var (file, type, text) = format switch
        {
            "svg" => ($"{stem}.svg", "image/svg+xml", DiagramExport.Svg(Model.Layout, Model.Title)),
            "mermaid" => ($"{stem}.mmd", "text/plain", DiagramExport.Mermaid(Model.Layout)),
            "drawio" => ($"{stem}.drawio", "application/xml", DiagramExport.DrawIo(Model.Layout, Model.Title)),
            _ => ($"{stem}.csv", "text/csv", DiagramExport.Csv(Model.InventoryRows()))
        };
        await Js.InvokeVoidAsync("azureTopology.download", lifetime.Token, file, type, text);
    }

    // The report always shows the overview chart, whatever the current view, with the same documentation choice,
    // tag grouping and comparison.
    private async Task DownloadReportAsync()
    {
        if (State.Snapshot is not { } snapshot)
            return;
        var overview = new ExplorerModel(Index, new ExplorerOptions { View = ExplorerView.Overview }, cardLimit: cardLimit).Layout;
        var now = DateTimeOffset.UtcNow;
        var file = $"azure-topology-report-{Slug(snapshot.Title)}-{now:yyyyMMdd-HHmm}.html";
        await Js.InvokeVoidAsync("azureTopology.download", lifetime.Token, file, "text/html", ReportExport.Html(Index, overview, now));
    }

    private static string Slug(string value)
    {
        var slug = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
            slug.Append(char.IsAsciiLetterOrDigit(character) ? character : '-');
        var text = string.Join('-', slug.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? "view" : text[..Math.Min(text.Length, 60)];
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public void Dispose()
    {
        TopologyService.Changed -= OnServiceChanged;
        searchDelay?.Cancel();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
