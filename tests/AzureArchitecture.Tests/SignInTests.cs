using System.Text.Json;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AzureArchitecture.Tests.Simulation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace AzureArchitecture.Tests;

// Microsoft Entra ID sign-in, without reaching Entra ID: the sign-in metadata is supplied in advance, and signed-in
// users come from a test cookie that stands in for the session cookie Entra ID sign-in would set.
public sealed class SignInTests(BrowserFixture fixture) : IClassFixture<BrowserFixture>, IAsyncLifetime
{
    private const string Tenant = "77777777-7777-4777-8777-777777777777";
    private const string ClientId = "99999999-9999-4999-8999-999999999999";
    private SimulationHost host = null!;

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        host = await SimulationHost.StartAsync(0, timeout.Token, autoAnalyse: false, arguments:
        [
            "--Authentication:Mode", "EntraId", "--Authentication:ViewerRole", "Topology.Reader", "--Authentication:OperatorRole", "Topology.Operator",
            "--AzureAd:Instance", "https://login.microsoftonline.com/", "--AzureAd:TenantId", Tenant, "--AzureAd:ClientId", ClientId
        ], configure: builder =>
        {
            // The handler reads sign-in metadata through its configuration manager, which would download it.
            builder.Services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0",
                    AuthorizationEndpoint = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize",
                    TokenEndpoint = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token",
                    EndSessionEndpoint = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/logout"
                };
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(options.Configuration);
            });
            builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestUserHandler>(TestUserHandler.SchemeName, null);
            builder.Services.PostConfigure<AuthenticationOptions>(options => options.DefaultAuthenticateScheme = TestUserHandler.SchemeName);
        });
    }

    public async Task DisposeAsync() => await host.DisposeAsync();

    [Fact]
    public async Task Sends_visitors_to_microsoft_entra_id_before_serving_pages_files_or_the_live_connection()
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(host.Address) };

        foreach (var path in new[] { "/", "/?view=security", "/_framework/blazor.web.js", "/_blazor/negotiate?negotiateVersion=1" })
        {
            using var response = path.StartsWith("/_blazor", StringComparison.Ordinal)
                ? await client.PostAsync(path, null) : await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location!.AbsoluteUri;
            Assert.StartsWith($"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize?", location);
            Assert.Contains($"client_id={ClientId}", location);
        }

        // Health probes can't sign in, so the health endpoint answers without a sign-in, and says nothing else.
        using (var health = await client.GetAsync("/healthz"))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Equal("Healthy", JsonDocument.Parse(await health.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        }

        // A signed-in user without the viewer role is refused, with the role named.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"{TestUserHandler.Cookie}=Sam%20Visitor:");
        using var refused = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("Topology.Reader", await refused.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("Robin Reader", "Topology.Reader", false)]
    [InlineData("Olga Operator", "Topology.Operator", true)]
    public async Task Shows_the_signed_in_user_and_keeps_azure_refresh_and_analysis_to_operators(string name, string role, bool operates)
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1600, Height = 1000 } });
        await context.AddCookiesAsync([new Microsoft.Playwright.Cookie { Name = TestUserHandler.Cookie, Value = $"{Uri.EscapeDataString(name)}:{role}", Url = host.Address }]);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);

        var response = await page.GotoAsync(host.Address);

        Assert.Equal(200, response?.Status);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Azure topology", Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator(".header-user")).ToHaveTextAsync(name);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Download report" })).ToBeEnabledAsync();
        var refresh = page.GetByRole(AriaRole.Button, new() { Name = "Refresh Azure" });
        if (operates)
            await Expect(refresh).ToBeEnabledAsync();
        else
        {
            await Expect(refresh).ToBeDisabledAsync();
            await Expect(refresh).ToHaveAttributeAsync("title", "Needs the Topology.Operator role");
        }
        Assert.Empty(errors);
    }
}

// Signs in the user named in a test cookie, with the roles listed after a colon and joined by plus signs.
internal sealed class TestUserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestUser";
    public const string Cookie = "topology-test-user";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(Cookie, out var value) || value.Split(':') is not [var name, var roles])
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new("name", Uri.UnescapeDataString(name)) };
        claims.AddRange(roles.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(role => new Claim("roles", role)));
        var identity = new ClaimsIdentity(claims, SchemeName, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
