using AzureArchitecture.Visualiser.Components;
using AzureArchitecture.Visualiser.Services;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5164");

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddHttpClient<OpenAiArchitecture>(client => client.Timeout = TimeSpan.FromSeconds(80))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<ArchitectureStore>();
builder.Services.AddHostedService(services => services.GetRequiredService<ArchitectureStore>());

var app = builder.Build();
if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
