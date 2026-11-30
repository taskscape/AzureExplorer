using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AzureArchitecture.Visualiser.Services;
using Microsoft.Extensions.Configuration;

namespace AzureArchitecture.Tests.Simulation;

internal sealed class DocumentAnalysisReplay : HttpMessageHandler
{
    private readonly JsonElement responses = FixtureFiles.ReadJson("document-analysis.json");

    public ConcurrentQueue<string> Requests { get; } = new();

    // Documents, by file name, whose analysis OpenAI refuses because the account has no quota left.
    public ConcurrentDictionary<string, bool> OutOfQuota { get; } = new(StringComparer.Ordinal);

    // The address and credentials every request must carry. The defaults match the OpenAI platform.
    public string ExpectedUri { get; init; } = "https://api.openai.com/v1/responses";
    public Func<HttpRequestMessage, bool> Authorized { get; init; } = static request =>
        request.Headers.Authorization is { Scheme: "Bearer", Parameter: "fixture-only" } && !request.Headers.Contains("api-key");

    public OpenAiTopologyExtractor CreateExtractor(HttpClient client, IConfiguration configuration) =>
        new(client, configuration) { ReadApiKey = static () => "fixture-only" };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != ExpectedUri ||
            !Authorized(request) || request.Content is null)
            throw new InvalidOperationException("Unexpected document analysis request.");

        using var body = await JsonDocument.ParseAsync(await request.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        using var input = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
        var file = input.RootElement.GetProperty("file").GetString()!.Replace('\\', '/');
        Requests.Enqueue(file);
        if (OutOfQuota.ContainsKey(file))
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"message":"You exceeded your current quota.","type":"insufficient_quota","code":"insufficient_quota"}}""")
            };
        var inventory = input.RootElement.GetProperty("inventory").EnumerateArray().ToArray();
        var result = JsonNode.Parse(responses.GetProperty(file).GetRawText())!;
        foreach (var link in result["links"]!.AsArray())
        {
            foreach (var endpoint in new[] { "from", "to" })
            {
                var reference = link![endpoint]!.GetValue<string>();
                if (reference.StartsWith('@'))
                {
                    var match = inventory.SingleOrDefault(resource => resource.GetProperty("name").GetString() == reference[1..]);
                    if (match.ValueKind != JsonValueKind.Undefined)
                        link[endpoint] = match.GetProperty("key").GetString();
                }
            }
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                status = "completed",
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = result.ToJsonString() } } } }
            })
        };
    }
}
