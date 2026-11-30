using System.IO.Compression;
using System.Text.Json;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;
using Microsoft.Extensions.Configuration;

namespace AzureArchitecture.Tests;

public sealed class DocumentationTests
{
    [Fact]
    public async Task Reads_nested_markdown_and_word_and_reports_unreadable_supported_files()
    {
        using var directory = new TemporaryDirectory();
        var nested = Path.Combine(directory.Path, "runbooks");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(nested, "main.MD"), "A hybrid runbook.");
        await File.WriteAllTextAsync(Path.Combine(nested, "ignored.exe"), "Unsupported extension");
        await File.WriteAllTextAsync(Path.Combine(nested, "empty.txt"), " \t\n");
        await File.WriteAllTextAsync(Path.Combine(nested, "binary.json"), "before\0after");
        await File.WriteAllBytesAsync(Path.Combine(nested, "large.yaml"), new byte[256 * 1024 + 1]);
        await File.WriteAllTextAsync(Path.Combine(nested, "broken.docx"), "Invalid Word archive");
        await using (var stream = File.Create(Path.Combine(nested, "handoff.docx")))
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
            await using var writer = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
            await writer.WriteAsync("""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p><w:r><w:t>Warehouse</w:t></w:r><w:r><w:t> Bridge</w:t></w:r></w:p>
                  <w:p><w:r><w:t>Publishes adjustments.</w:t></w:r></w:p></w:body>
                </w:document>
                """);
        }

        var (documents, notice, retryRequired) = await ArchitectureDocumentReader.ReadAsync(directory.Path, CancellationToken.None);

        Assert.Equal("4 document(s) skipped. Check format, access and size.", notice);
        Assert.False(retryRequired);
        Assert.Collection(documents,
            word => Assert.Equal(new ArchitectureDocument(Path.Combine("runbooks", "handoff.docx"), "Warehouse Bridge\nPublishes adjustments."), word),
            markdown => Assert.Equal(new ArchitectureDocument(Path.Combine("runbooks", "main.MD"), "A hybrid runbook."), markdown));
    }

    [Fact]
    public async Task Reads_at_most_one_hundred_supported_documents_in_stable_order()
    {
        using var directory = new TemporaryDirectory();
        for (var index = 101; index >= 0; index--)
            await File.WriteAllTextAsync(Path.Combine(directory.Path, $"{index:000}.md"), "Simulated instructions.");

        var (documents, notice, _) = await ArchitectureDocumentReader.ReadAsync(directory.Path, CancellationToken.None);

        Assert.Equal(100, documents.Length);
        Assert.Equal("000.md", documents[0].Name);
        Assert.Equal("099.md", documents[^1].Name);
        Assert.Equal("2 document(s) skipped. Check format, access and size.", notice);
    }

    [Fact]
    public async Task Retries_a_locked_document_when_its_folder_stamp_is_unchanged()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var host = await SimulationHost.StartAsync(0, deadline.Token, autoAnalyse: false);
        var refresh = host.RefreshService;
        var path = Path.Combine(refresh.DocumentationPath, "temporary-lock.md");
        var staged = Path.Combine(Path.GetDirectoryName(refresh.DocumentationPath)!, "temporary-lock.md");
        await File.WriteAllTextAsync(staged, "A recovered runbook.", deadline.Token);

        string? stamp;
        await using (var locked = File.Open(staged, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            File.Move(staged, path);
            stamp = ArchitectureDocumentReader.Stamp(refresh.DocumentationPath);
            while (refresh.Current.DocumentationNotice is null)
                await Task.Delay(50, deadline.Token);
            Assert.DoesNotContain("temporary-lock.md", refresh.Current.Documents);
        }

        Assert.Equal(stamp, ArchitectureDocumentReader.Stamp(refresh.DocumentationPath));
        while (refresh.Current.DocumentationNotice is not null)
            await Task.Delay(50, deadline.Token);
        Assert.Contains("temporary-lock.md", refresh.Current.Documents);
        Assert.True(refresh.Current.Terms.Mentions("recovered"));
    }

    [Fact]
    public async Task Merges_evidence_backed_document_flows_and_reuses_the_referenced_transit_network()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var (docs, notice, _) = await ArchitectureDocumentReader.ReadAsync(Path.Combine(FixtureFiles.Root, "Documentation"), CancellationToken.None);
        Assert.Null(notice);
        using var replay = new DocumentAnalysisReplay();
        using var client = new HttpClient(replay, disposeHandler: false);
        var extractor = replay.CreateExtractor(client, new ConfigurationBuilder().Build());
        var results = await Task.WhenAll(docs.Select(document => extractor.AnalyseAsync(document, snapshot.Resources,
            snapshot.SubscriptionIds, CancellationToken.None)));
        var topology = DocumentTopology.Merge(results.Concat(results));

        Assert.Equal(3, replay.Requests.Count);
        Assert.Equal(6, topology.Groups.Length);
        Assert.Equal(10, topology.Resources.Length);
        Assert.Equal(19, topology.Links.Length);
        var transit = Assert.Single(topology.Resources, entry => entry.Resource.Name == "shared-transit-vnet");
        var original = Assert.Single(snapshot.Resources, resource => resource.Name == "shared-transit-vnet");
        Assert.Equal(original.Id, transit.Resource.Id);
        var transitGroup = Assert.Single(topology.Groups, group => group.Key == transit.Resource.Group);
        Assert.Equal("22222222-2222-4222-8222-222222222222", transitGroup.Scope);
        Assert.Equal(DocumentTopology.Ungrouped.Key, Assert.Single(topology.Resources, entry => entry.Resource.Name == "Parcel Notify").Resource.Group);
        Assert.All(topology.Resources, entry => AssertEvidence(entry.Evidence.File, entry.Evidence.Quote));
        Assert.All(topology.Groups.Where(group => group.Evidence is not null), group => AssertEvidence(group.Evidence!.File, group.Evidence.Quote));
        Assert.All(topology.Links, link =>
        {
            Assert.Equal(EvidenceSource.Documentation, link.Source);
            AssertEvidence(link.Document!, link.Evidence);
        });

        var resources = snapshot.Resources.Concat(topology.Resources.Select(entry => entry.Resource))
            .DistinctBy(resource => resource.Id, StringComparer.OrdinalIgnoreCase).ToLookup(resource => resource.Name, resource => resource.Id);
        AssertFlow("order-routing-api", "order-intake", "Validated orders");
        AssertFlow("warehouse-dispatch", "Warehouse Bridge", "Fulfillment commands");
        AssertFlow("Warehouse Bridge", "stock-adjustments", "Inventory deltas");
        AssertFlow("Telemetry Relay", "equipment-telemetry", "Normalized equipment readings");
        AssertFlow("Manifest Spooler", "dispatch-evidence", "Signed daily manifests");
        AssertFlow("Recovery Vault", "fulfillment-worker", "Verified restore manifest");

        void AssertFlow(string from, string to, string channel)
        {
            var link = Assert.Single(topology.Links, entry => entry.Channel == channel);
            Assert.Equal((resources[from].Single(), resources[to].Single(), ConnectionKind.DataFlow), (link.From, link.To, link.Kind));
        }

        void AssertEvidence(string file, string quote) =>
            Assert.Contains(quote, Assert.Single(docs, doc => doc.Name == file).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reuses_saved_extraction_for_an_identical_request_and_refetches_after_edits_or_corruption()
    {
        using var directory = new TemporaryDirectory();
        using var replay = new DocumentAnalysisReplay();
        using var client = new HttpClient(replay, disposeHandler: false);
        var config = new ConfigurationBuilder().Build();
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var document = new ArchitectureDocument("order-pipeline.md", await File.ReadAllTextAsync(
            Path.Combine(FixtureFiles.Root, "Documentation", "order-pipeline.md")));
        var first = await AnalyseAsync(document);
        var cacheFile = Assert.Single(Directory.EnumerateFiles(directory.Path, "*.json"));
        var cached = await AnalyseAsync(document);

        Assert.Equal(6, first.Links.Length);
        Assert.Equal(first.Links, cached.Links);
        Assert.Single(replay.Requests);

        await File.WriteAllTextAsync(cacheFile, "{damaged");
        Assert.Equal(first.Links, (await AnalyseAsync(document)).Links);
        Assert.Equal(2, replay.Requests.Count);

        var changed = document with { Text = document.Text.Replace("order-routing-api publishes validated orders to order-intake.",
            "Orders enter the queue after validation.", StringComparison.Ordinal) };
        var refreshed = await AnalyseAsync(changed);
        Assert.Equal(3, replay.Requests.Count);
        Assert.Equal(5, refreshed.Links.Length);
        Assert.DoesNotContain(refreshed.Links, link => link.Channel == "Validated orders");

        Task<DocumentTopology> AnalyseAsync(ArchitectureDocument source) => replay.CreateExtractor(client, config)
            .AnalyseAsync(source, snapshot.Resources, snapshot.SubscriptionIds, new AnalysisCache(directory.Path), CancellationToken.None);
    }

    [Fact]
    public async Task Sends_azure_openai_requests_with_the_resource_key_or_a_reused_entra_token()
    {
        const string endpoint = "https://northstar-ai.openai.azure.com/openai/v1";
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var document = await ReadFixtureAsync("order-pipeline.md");

        using var keyed = new DocumentAnalysisReplay
        {
            ExpectedUri = endpoint + "/responses",
            Authorized = request => request.Headers.TryGetValues("api-key", out var values) && values.Single() == "azure-key" &&
                request.Headers.Authorization is null
        };
        using var keyedClient = new HttpClient(keyed, disposeHandler: false);
        var keyExtractor = new OpenAiTopologyExtractor(keyedClient, Settings(("OpenAI:Endpoint", endpoint + "/"), ("OpenAI:Model", "northstar-extractor")))
        {
            ReadApiKey = static () => "azure-key"
        };
        Assert.True(keyExtractor.IsAzure);
        Assert.Equal(6, (await keyExtractor.AnalyseAsync(document, snapshot.Resources, snapshot.SubscriptionIds, CancellationToken.None)).Links.Length);
        Assert.Equal("Set AZURE_OPENAI_API_KEY on the visualiser process to analyse documents.",
            new OpenAiTopologyExtractor(keyedClient, Settings(("OpenAI:Endpoint", endpoint))).ConfigurationHint);

        var tokens = 0;
        using var signedIn = new DocumentAnalysisReplay
        {
            ExpectedUri = endpoint + "/responses",
            Authorized = request => request.Headers.Authorization is { Scheme: "Bearer", Parameter: "entra-token" } && !request.Headers.Contains("api-key")
        };
        using var signedInClient = new HttpClient(signedIn, disposeHandler: false);
        var tokenExtractor = new OpenAiTopologyExtractor(signedInClient, Settings(("OpenAI:Endpoint", endpoint), ("OpenAI:Authentication", "AzureCli")))
        {
            ReadApiKey = static () => null,
            ReadAzureToken = _ =>
            {
                tokens++;
                return Task.FromResult("entra-token");
            }
        };
        Assert.True(tokenExtractor.Configured);
        await tokenExtractor.AnalyseAsync(document, snapshot.Resources, snapshot.SubscriptionIds, CancellationToken.None);
        await tokenExtractor.AnalyseAsync(document, snapshot.Resources, snapshot.SubscriptionIds, CancellationToken.None);
        Assert.Equal(2, signedIn.Requests.Count);
        Assert.Equal(1, tokens);
    }

    [Theory]
    [InlineData("http://northstar-ai.openai.azure.com/openai/v1")]
    [InlineData("https://northstar-ai.openai.azure.com/openai/v1?api-version=preview")]
    [InlineData("https://user:secret@northstar-ai.openai.azure.com/openai/v1")]
    [InlineData("northstar-ai.openai.azure.com")]
    public void Refuses_endpoints_that_are_not_plain_https_addresses(string endpoint)
    {
        using var client = new HttpClient();
        var extractor = new OpenAiTopologyExtractor(client, Settings(("OpenAI:Endpoint", endpoint))) { ReadApiKey = static () => "key" };

        Assert.False(extractor.Configured);
        Assert.Equal("Set OpenAI:Endpoint to an https address without a query string.", extractor.ConfigurationHint);
    }

    [Fact]
    public async Task Keeps_saved_results_apart_for_different_endpoints()
    {
        using var directory = new TemporaryDirectory();
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var document = await ReadFixtureAsync("order-pipeline.md");
        using var openAi = new DocumentAnalysisReplay();
        using var openAiClient = new HttpClient(openAi, disposeHandler: false);
        using var azure = new DocumentAnalysisReplay
        {
            ExpectedUri = "https://northstar-ai.openai.azure.com/openai/v1/responses",
            Authorized = static request => request.Headers.Contains("api-key")
        };
        using var azureClient = new HttpClient(azure, disposeHandler: false);

        foreach (var (extractor, replay) in new[]
        {
            (openAi.CreateExtractor(openAiClient, Settings()), openAi),
            (new OpenAiTopologyExtractor(azureClient, Settings(("OpenAI:Endpoint", "https://northstar-ai.openai.azure.com/openai/v1")))
                { ReadApiKey = static () => "azure-key" }, azure)
        })
        {
            await extractor.AnalyseAsync(document, snapshot.Resources, snapshot.SubscriptionIds, new AnalysisCache(directory.Path), CancellationToken.None);
            await extractor.AnalyseAsync(document, snapshot.Resources, snapshot.SubscriptionIds, new AnalysisCache(directory.Path), CancellationToken.None);
            Assert.Single(replay.Requests);
        }
        Assert.Equal(2, Directory.EnumerateFiles(directory.Path, "*.json").Count());
    }

    private static IConfiguration Settings(params (string Key, string Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value))).Build();

    private static async Task<ArchitectureDocument> ReadFixtureAsync(string name) =>
        new(name, await File.ReadAllTextAsync(Path.Combine(FixtureFiles.Root, "Documentation", name)));

    [Fact]
    public void Records_documented_arm_ids_in_captured_subscriptions_that_the_inventory_lacks()
    {
        const string subscription = "11111111-1111-4111-8111-111111111111";
        const string retired = $"/subscriptions/{subscription}/resourceGroups/rg-old/providers/Microsoft.Web/sites/retired-api";
        const string evidence = $"The retired-api app ({retired}) still receives order callbacks.";
        var response = JsonSerializer.SerializeToElement(new
        {
            groups = Array.Empty<object>(),
            resources = new[] { new { key = "x1", name = "retired-api", type = "App", group = "", armId = retired, evidence } },
            links = Array.Empty<object>()
        });

        var result = OpenAiTopologyExtractor.ReadTopology(response, "legacy.md", evidence, [], new Dictionary<string, TopologyResource>(),
            [subscription]);

        Assert.Empty(result.Resources);
        var missing = Assert.Single(result.MissingResources);
        Assert.Equal(("retired-api", retired, "legacy.md"), (missing.Name, missing.ArmId, missing.Evidence.File));
        Assert.Single(DocumentTopology.Merge([result, result]).MissingResources);
    }

    [Fact]
    public void Finds_quoted_arm_ids_in_captured_subscriptions_that_the_inventory_lacks_without_the_model()
    {
        const string captured = "11111111-1111-4111-8111-111111111111";
        const string retired = $"/subscriptions/{captured}/resourceGroups/rg-old/providers/Microsoft.ServiceBus/namespaces/sb-retired";
        const string known = $"/subscriptions/{captured}/resourceGroups/rg-orders/providers/Microsoft.Web/sites/orders-api";
        const string upperRetired = $"/SUBSCRIPTIONS/{captured}/RESOURCEGROUPS/RG-OLD/PROVIDERS/MICROSOFT.SQL/SERVERS/SQL-RETIRED";
        var inventory = new Dictionary<string, TopologyResource>(StringComparer.OrdinalIgnoreCase)
        {
            [known] = new(known, "orders-api", "Microsoft.Web/sites", "rg-orders", "westeurope", null, null, null)
        };
        var document = new ArchitectureDocument("legacy.md", string.Join("\r\n",
            "# Legacy",
            $"The old queue `{retired}` buffered order events.",
            $"The API {known.ToUpperInvariant()} is still live.",
            "A partner runs /subscriptions/22222222-2222-4222-8222-222222222222/resourceGroups/rg-partner/providers/Microsoft.Web/sites/partner-api.",
            $"Portal: https://portal.azure.com/#resource{known}/overview",
            $"Repeated: {retired}.",
            $"Bold: **{known}**",
            $"Shouted: {upperRetired}"));

        var missing = OpenAiTopologyExtractor.QuotedMissingResources(document, inventory, [captured]);

        Assert.Equal([retired, upperRetired], missing.Select(reference => reference.ArmId));
        Assert.Equal(("sb-retired", "legacy.md"), (missing[0].Name, missing[0].Evidence.File));
        Assert.Equal($"The old queue `{retired}` buffered order events.", missing[0].Evidence.Quote);
    }

    [Fact]
    public async Task Ignores_a_missing_arm_id_that_the_model_returns_cut_off_at_an_excerpt_end()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var known = snapshot.Resources.First(resource => !resource.External && resource.ParentId is null && resource.Group.Length > 0);
        var truncated = known.Id[..^3];
        using var client = new HttpClient(new EmptyExtraction(new
        {
            groups = Array.Empty<object>(),
            resources = new[] { new { key = "x1", name = known.Name[..^3], type = "", group = "", armId = truncated, evidence = truncated } },
            links = Array.Empty<object>()
        }));
        var extractor = new OpenAiTopologyExtractor(client, Settings()) { ReadApiKey = static () => "key" };

        var result = await extractor.AnalyseAsync(new ArchitectureDocument("known.md", $"Orders live in {known.Id}."),
            snapshot.Resources, snapshot.SubscriptionIds, CancellationToken.None);

        Assert.Empty(result.MissingResources);
    }

    [Fact]
    public async Task Reports_a_quoted_missing_arm_id_when_the_model_returns_no_resources()
    {
        var snapshot = await new AzureCliReplay().CaptureAsync(CancellationToken.None);
        var retired = $"/subscriptions/{snapshot.SubscriptionIds[0]}/resourceGroups/rg-old/providers/Microsoft.Sql/servers/sql-retired";
        using var client = new HttpClient(new EmptyExtraction());
        var extractor = new OpenAiTopologyExtractor(client, Settings()) { ReadApiKey = static () => "key" };

        var result = await extractor.AnalyseAsync(new ArchitectureDocument("retired.md", $"Orders were kept in {retired} until 2025."),
            snapshot.Resources, snapshot.SubscriptionIds, CancellationToken.None);

        Assert.Equal(retired, Assert.Single(result.MissingResources).ArmId);
    }

    // Answers every extraction request with a fixed result, empty by default.
    private sealed class EmptyExtraction(object? extraction = null) : HttpMessageHandler
    {
        private readonly string text = JsonSerializer.Serialize(extraction ?? new
        {
            groups = Array.Empty<object>(), resources = Array.Empty<object>(), links = Array.Empty<object>()
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    status = "completed",
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } }
                }), System.Text.Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task Stamps_the_documentation_folder_so_unchanged_documents_are_not_read_again()
    {
        using var directory = new TemporaryDirectory();
        Assert.Null(ArchitectureDocumentReader.Stamp(Path.Combine(directory.Path, "missing")));
        var file = Path.Combine(directory.Path, "orders.md");
        await File.WriteAllTextAsync(file, "orders-api sends orders to sb-orders.");
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "ignored.bin"), "not documentation");

        var first = ArchitectureDocumentReader.Stamp(directory.Path);
        Assert.Equal(first, ArchitectureDocumentReader.Stamp(directory.Path));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "ignored.exe"), "still not documentation");
        Assert.Equal(first, ArchitectureDocumentReader.Stamp(directory.Path));

        await File.AppendAllTextAsync(file, " It retries for an hour.");
        Assert.NotEqual(first, ArchitectureDocumentReader.Stamp(directory.Path));
    }

    [Fact]
    public void Matches_resource_names_in_documents_as_whole_words()
    {
        var terms = DocumentTerms.From([new ArchitectureDocument("a.md", "The orders-api (see orders.example.test) writes to `sql-orders`.")]);

        Assert.True(terms.Mentions("orders-api"));
        Assert.True(terms.Mentions("SQL-ORDERS"));
        Assert.True(terms.Mentions("orders.example.test"));
        Assert.True(terms.Mentions("orders"));
        Assert.False(terms.Mentions("orders-ap"));
        Assert.False(terms.Mentions("api-orders"));
    }

    [Fact]
    public void Ignores_invented_evidence_unresolved_endpoints_and_self_links()
    {
        const string evidence = "Bridge Server sends stock records to Orders API.";
        const string source = "The Bridge Server belongs to Warsaw Systems. " + evidence;
        var response = JsonSerializer.SerializeToElement(new
        {
            groups = new[]
            {
                new { key = "g1", name = "Warsaw Systems", scope = "on-premises", evidence = "The Bridge Server belongs to Warsaw Systems." },
                new { key = "g2", name = "Invented group", scope = "", evidence = "Invented group is here." }
            },
            resources = new[]
            {
                new { key = "x1", name = "Bridge Server", type = "Agent", group = "g1", evidence = "The Bridge Server belongs to Warsaw Systems." },
                new { key = "x2", name = "Fabricated", type = "Agent", group = "g2", evidence }
            },
            links = new[]
            {
                new { from = "x1", to = "r1", kind = "dataFlow", channel = "Stock records", evidence },
                new { from = "x1", to = "r9", kind = "dataFlow", channel = "Unknown endpoint", evidence },
                new { from = "x1", to = "r1", kind = "dataFlow", channel = "Invented quote", evidence = "The Bridge deletes the order." },
                new { from = "x1", to = "x1", kind = "dependency", channel = "Self link", evidence },
                new { from = "x1", to = "x2", kind = "dependency", channel = "Invented resource", evidence }
            }
        });

        var result = OpenAiTopologyExtractor.ReadTopology(response, "hybrid.md", source,
            new Dictionary<string, string> { ["r1"] = "orders-api" }, new Dictionary<string, TopologyResource>(), []);

        Assert.Empty(Assert.Single(result.Groups.Distinct()).Scope);
        var bridge = Assert.Single(result.Resources);
        Assert.Equal("Bridge Server", bridge.Resource.Name);
        Assert.Equal(new Connection(bridge.Resource.Id, "orders-api", ConnectionKind.DataFlow, "Stock records",
            EvidenceSource.Documentation, evidence, "hybrid.md"), Assert.Single(result.Links));
    }
}
