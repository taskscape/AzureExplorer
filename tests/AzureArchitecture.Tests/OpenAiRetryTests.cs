using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AzureArchitecture.Tests.Simulation;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Services;
using Microsoft.Extensions.Configuration;

namespace AzureArchitecture.Tests;

public sealed class OpenAiRetryTests
{
    private static readonly ArchitectureDocument Document = new("orders.md", "orders-api sends orders to sb-orders.");

    private static OpenAiTopologyExtractor Extractor(HttpClient client, TimeSpan? maxServerDelay = null, params (string Key, string Value)[] settings) =>
        new(client, new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting =>
            KeyValuePair.Create(setting.Key, (string?)setting.Value))).Build())
        {
            ReadApiKey = static () => "key", MaxRetryDelay = TimeSpan.FromMilliseconds(20),
            MaxServerDelay = maxServerDelay ?? TimeSpan.FromSeconds(60)
        };

    private static Task<DocumentTopology> AnalyseAsync(OpenAiTopologyExtractor extractor) =>
        extractor.AnalyseAsync(Document, [], [], CancellationToken.None);

    [Fact]
    public async Task Retries_throttling_no_sooner_than_openai_asks()
    {
        var openAi = new Scripted(Scripted.Failure(HttpStatusCode.TooManyRequests, "rate_limit_exceeded", ("retry-after-ms", "300")));
        using var client = new HttpClient(openAi);
        var watch = Stopwatch.StartNew();

        await AnalyseAsync(Extractor(client));

        Assert.Equal(2, openAi.Requests.Count);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(280), $"Retried after {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task Retries_server_errors_timeouts_and_dropped_connections()
    {
        var openAi = new Scripted(Scripted.Failure(HttpStatusCode.ServiceUnavailable), Scripted.Failure(HttpStatusCode.RequestTimeout), Scripted.Dropped);
        using var client = new HttpClient(openAi);

        await AnalyseAsync(Extractor(client));

        Assert.Equal(4, openAi.Requests.Count);
    }

    [Fact]
    public async Task Gives_up_after_four_attempts_and_says_so()
    {
        var openAi = new Scripted(Enumerable.Repeat(Scripted.Failure(HttpStatusCode.InternalServerError, "server_error"), 10).ToArray());
        using var client = new HttpClient(openAi);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AnalyseAsync(Extractor(client)));

        Assert.Equal(4, openAi.Requests.Count);
        Assert.Equal("OpenAI returned HTTP 500 (server_error) for orders.md after 4 attempts. OpenAI is failing. Try again later.", error.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "insufficient_quota", "The account has no quota left. Check its plan and billing.")]
    [InlineData(HttpStatusCode.BadRequest, "context_length_exceeded", "The document excerpt is too long for the model.")]
    [InlineData(HttpStatusCode.NotFound, "model_not_found", "Check OpenAI:Model, or the Azure deployment name.")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_api_key", "The key in OPENAI_API_KEY was refused.")]
    public async Task Reports_what_retrying_cannot_fix_at_once_without_openais_message(HttpStatusCode status, string code, string advice)
    {
        var openAi = new Scripted(Scripted.Failure(status, code));
        using var client = new HttpClient(openAi);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AnalyseAsync(Extractor(client)));

        Assert.Single(openAi.Requests);
        Assert.Equal($"OpenAI returned HTTP {(int)status} ({code}) for orders.md. {advice}", error.Message);
        Assert.DoesNotContain(Scripted.Message, error.Message);
    }

    [Fact]
    public async Task Fails_at_once_when_openai_asks_to_wait_longer_than_the_limit()
    {
        var openAi = new Scripted(Scripted.Failure(HttpStatusCode.TooManyRequests, "rate_limit_exceeded", ("retry-after", "120")));
        using var client = new HttpClient(openAi);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AnalyseAsync(Extractor(client, TimeSpan.FromMilliseconds(100))));

        Assert.Single(openAi.Requests);
        Assert.EndsWith("OpenAI is still rate limiting. Try again later, or lower OpenAI:Parallelism.", error.Message);
    }

    [Fact]
    public async Task Asks_azure_cli_for_a_new_token_once_when_the_cached_one_is_refused()
    {
        var tokens = new ConcurrentQueue<string>(["revoked", "fresh"]);
        var openAi = new Scripted(request => request.Headers.Authorization?.Parameter == "revoked"
            ? Scripted.Failure(HttpStatusCode.Unauthorized, "401")() : null);
        using var client = new HttpClient(openAi);
        var extractor = new OpenAiTopologyExtractor(client, new ConfigurationBuilder().AddInMemoryCollection([
            KeyValuePair.Create("OpenAI:Endpoint", (string?)"https://northstar-ai.openai.azure.com/openai/v1"),
            KeyValuePair.Create("OpenAI:Authentication", (string?)"AzureCli")]).Build())
        {
            ReadAzureToken = _ => Task.FromResult(tokens.TryDequeue(out var token) ? token : throw new InvalidOperationException("No more tokens."))
        };

        await AnalyseAsync(extractor);

        Assert.Equal(["Bearer revoked", "Bearer fresh"], openAi.Requests);
        Assert.Empty(tokens);
    }

    [Theory]
    [InlineData("incomplete", "max_output_tokens", "OpenAI stopped before finishing orders.md: the answer reached its length limit.")]
    [InlineData("incomplete", "content_filter", "OpenAI's content filter stopped the answer for orders.md.")]
    [InlineData("in_progress", "", "OpenAI did not complete the extraction for orders.md.")]
    public async Task Says_why_an_answer_holds_no_finished_extraction(string status, string reason, string message)
    {
        using var client = new HttpClient(new Scripted(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { status, incomplete_details = new { reason } }), Encoding.UTF8, "application/json")
        }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AnalyseAsync(Extractor(client)));

        Assert.Equal(message, error.Message);
    }

    [Fact]
    public async Task Keeps_the_other_documents_when_one_cannot_be_analysed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var host = await SimulationHost.StartAsync(0, timeout.Token, autoAnalyse: false,
            arguments: ["--OpenAI:Parallelism", "1"]);
        host.OpenAi.OutOfQuota["order-pipeline.md"] = true;

        await host.RefreshService.AnalyseDocumentsAsync(timeout.Token);

        var state = host.RefreshService.Current;
        Assert.Equal("OpenAI returned HTTP 429 (insufficient_quota) for order-pipeline.md. The account has no quota left. Check its plan and billing.",
            state.AnalysisNotice);
        Assert.False(state.Analysed);
        // Every document was sent, and the two that were answered are on the map.
        Assert.Equal(3, host.OpenAi.Requests.Count);
        Assert.Contains(state.Documentation.Links, link => link.Document == "continuity-and-recovery.md");
        Assert.DoesNotContain(state.Documentation.Links, link => link.Document == "order-pipeline.md");
    }

    // Answers with the scripted responses in order, then with an empty extraction. Records each request's credentials.
    private sealed class Scripted : HttpMessageHandler
    {
        public const string Message = "Prompt text that must not be repeated";
        private readonly ConcurrentQueue<Func<HttpResponseMessage>> script;
        private readonly Func<HttpRequestMessage, HttpResponseMessage?>? answer;

        public Scripted(params Func<HttpResponseMessage>[] responses) => script = new(responses);

        public Scripted(Func<HttpRequestMessage, HttpResponseMessage?> answer) : this() => this.answer = answer;

        public ConcurrentQueue<string> Requests { get; } = new();

        public static Func<HttpResponseMessage> Dropped => () => throw new HttpRequestException("Connection reset.");

        public static Func<HttpResponseMessage> Failure(HttpStatusCode status, string? code = null, params (string Name, string Value)[] headers) => () =>
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(code is null ? "" : JsonSerializer.Serialize(new { error = new { message = Message, type = code, code } }))
            };
            foreach (var (name, value) in headers)
                response.Headers.TryAddWithoutValidation(name, value);
            return response;
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.Headers.Authorization?.ToString() ?? request.Headers.GetValues("api-key").Single());
            var response = answer?.Invoke(request) ?? (script.TryDequeue(out var next) ? next() : Empty());
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Empty() => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                status = "completed",
                output = new[]
                {
                    new
                    {
                        type = "message",
                        content = new[] { new { type = "output_text", text = """{"groups":[],"resources":[],"links":[]}""" } }
                    }
                }
            }), Encoding.UTF8, "application/json")
        };
    }
}
