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
        builder.Services.AddSingleton<CaptureAzureSnapshot>(_ =>
        {
            var options = new CollectorOptions
            {
                Subscriptions = (builder.Configuration["Architecture:Subscriptions"] ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Tags = TagFilter.Parse(builder.Configuration["Architecture:TagKeys"])
            };
            return token => new AzureCollector(new AzureCli(), 6, options).CollectAsync(token);
        });
        builder.Services.AddSingleton<TopologyRefreshService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<TopologyRefreshService>());
        configure?.Invoke(builder);

        var app = builder.Build();
        if (!app.Environment.IsDevelopment())
            app.UseExceptionHandler("/Error", createScopeForErrors: true);

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        return app;
    }
}
