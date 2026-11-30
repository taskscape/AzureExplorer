using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Identity.Web;

namespace AzureArchitecture.Visualiser.Services;

// Who may use the visualiser. By default anyone who can reach its local address may. With Microsoft Entra ID sign-in,
// every page, file and live connection needs a signed-in user, who must hold the viewer role when one is configured.
// Refreshing Azure and analysing documents act with the server's own identity and can be kept to the operator role.
internal sealed class TopologyAccess(bool signInRequired, string? viewerRole, string? operatorRole)
{
    public const string SignOutPath = "/signout";

    public bool SignInRequired { get; } = signInRequired;
    public string? ViewerRole { get; } = viewerRole;
    public string? OperatorRole { get; } = operatorRole;

    public bool CanOperate(ClaimsPrincipal user) =>
        !SignInRequired || user.Identity?.IsAuthenticated == true && (OperatorRole is null || user.IsInRole(OperatorRole));

    public static string DisplayName(ClaimsPrincipal user) =>
        user.FindFirst("name")?.Value ?? user.Identity?.Name ?? user.FindFirst("preferred_username")?.Value ?? "Signed in";

    public static void Add(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var mode = configuration["Authentication:Mode"];
        if (string.IsNullOrWhiteSpace(mode) || mode.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton(new TopologyAccess(false, null, null));
            return;
        }
        if (!mode.Equals("EntraId", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Authentication:Mode must be None or EntraId.");

        var viewer = Blank(configuration["Authentication:ViewerRole"]);
        var operatorRole = Blank(configuration["Authentication:OperatorRole"]);
        builder.Services.AddSingleton(new TopologyAccess(true, viewer, operatorRole));
        builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApp(configuration.GetSection("AzureAd"));
        // A signed-in user without the role gets a plain refusal rather than a redirect to a sign-in UI this app doesn't have.
        builder.Services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            options.Events.OnRedirectToAccessDenied = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(viewer is null
                    ? "You are signed in but can't use Azure Topology."
                    : $"You are signed in but need the {viewer} role to use Azure Topology. Ask an administrator of the app registration to assign it.");
            });
        builder.Services.AddAuthorization(options =>
        {
            var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser();
            // Operators can always view.
            if (viewer is not null)
                policy.RequireRole(operatorRole is null ? [viewer] : [viewer, operatorRole]);
            options.FallbackPolicy = policy.Build();
        });
        builder.Services.AddCascadingAuthenticationState();
    }

    // Behind a reverse proxy that ends TLS, such as App Service or Container Apps, the forwarded scheme keeps the
    // sign-in redirect on https. Only turn it on behind such a proxy, because it trusts the forwarded headers.
    public static void UseForwardedHeaders(WebApplication app)
    {
        if (!app.Configuration.GetValue("Hosting:ForwardedHeaders", false))
            return;
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        app.UseForwardedHeaders(options);
    }

    public static void UseSignIn(WebApplication app)
    {
        if (!app.Services.GetRequiredService<TopologyAccess>().SignInRequired)
            return;
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet(SignOutPath, () => Results.SignOut(new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
