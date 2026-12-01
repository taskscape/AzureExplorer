using AzureArchitecture.Collector;
using AzureArchitecture.Topology;
using AzureArchitecture.Visualiser.Components;
using AzureArchitecture.Visualiser.Services;

VisualiserApplication.Build(args).Run();

internal static class VisualiserApplication
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(VisualiserApplication).Assembly.GetName().Name
        });
        builder.WebHost.UseStaticWebAssets();
        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
            builder.WebHost.UseUrls("http://localhost:5164");

        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddHttpClient<OpenAiTopologyExtractor>(client => client.Timeout = TimeSpan.FromSeconds(80))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // Refresh Azure reads Resource Manager over HTTPS by default. Architecture:Transport=cli starts Azure CLI per request.
        builder.Services.AddSingleton(services => new AzureRestTransport(logger: services.GetRequiredService<ILogger<AzureRestTransport>>()));
        builder.Services.AddSingleton<CaptureAzureSnapshot>(services =>
        {
            var costDays = Math.Clamp(builder.Configuration.GetValue("Architecture:CostDays", 0), 0, 365);
            var options = new CollectorOptions
            {
                Subscriptions = (builder.Configuration["Architecture:Subscriptions"] ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                ManagementGroup = builder.Configuration["Architecture:ManagementGroup"],
                Tags = TagFilter.Parse(builder.Configuration["Architecture:TagKeys"]),
                Costs = costDays > 0,
                CostDays = Math.Max(1, costDays),
                ChangeDays = Math.Clamp(builder.Configuration.GetValue("Architecture:ChangeDays", 0), 0, AzureCollector.MaximumChangeDays),
                TelemetryDays = Math.Clamp(builder.Configuration.GetValue("Architecture:TelemetryDays", 0), 0, ObservedCalls.MaximumDays),
                Timeout = TimeSpan.FromMinutes(Math.Clamp(builder.Configuration.GetValue("Architecture:CaptureTimeoutMinutes", 30), 1, 240))
            };
            var cli = string.Equals(builder.Configuration["Architecture:Transport"], "cli", StringComparison.OrdinalIgnoreCase);
            var logs = services.GetRequiredService<ILoggerFactory>();
            return token => new AzureCollector(cli ? new AzureCli(logs.CreateLogger<AzureCli>()).ReadAsync
                : services.GetRequiredService<AzureRestTransport>().ReadAsync, 6, options, logs.CreateLogger<AzureCollector>()).CollectAsync(token);
        });
        builder.Services.AddSingleton<TopologyRefreshService>();
        builder.Services.AddHealthChecks().AddCheck<TopologyHealth>("topology");
        builder.Services.AddHostedService(services => services.GetRequiredService<TopologyRefreshService>());
        // Optional Microsoft Entra ID sign-in for a hosted deployment. The default is local access without sign-in.
        TopologyAccess.Add(builder);
        configure?.Invoke(builder);

        var app = builder.Build();
        TopologyAccess.UseForwardedHeaders(app);
        if (!app.Environment.IsDevelopment())
            app.UseExceptionHandler("/Error", createScopeForErrors: true);

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        TopologyAccess.UseSignIn(app);
        TopologyHealth.Map(app);
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        return app;
    }
}
