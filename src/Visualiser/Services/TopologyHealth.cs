using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AzureArchitecture.Visualiser.Services;

// Answers /healthz for load balancers and uptime checks, which can't sign in. It says only whether the visualiser is
// working and why not, in fixed sentences, never resource names, notices or errors. Unhealthy (HTTP 503) means the
// refresh loop keeps failing, which a restart may fix. Degraded (HTTP 200) means the app works but its data is missing,
// unreadable or older than Architecture:StaleAfterMinutes, or the last Refresh Azure failed: a restart won't fix those.
internal sealed class TopologyHealth(TopologyRefreshService refresh, IConfiguration configuration) : IHealthCheck
{
    public const string Path = "/healthz";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var state = refresh.Current;
        var data = new Dictionary<string, object>();
        if (state.Snapshot is { } captured)
            data["snapshotCapturedAt"] = captured.CapturedAt;
        if (refresh.RefreshFailing)
            return Task.FromResult(HealthCheckResult.Unhealthy("The visualiser can't refresh its state. The server log has the error.", data: data));

        var reasons = new List<string>();
        if (state.Snapshot is null)
            reasons.Add(File.Exists(refresh.SnapshotPath) ? "The snapshot can't be read." : "No snapshot has been published yet.");
        else if (state.SnapshotNotice is not null)
            reasons.Add("The latest snapshot can't be read, so an earlier one is shown.");
        var staleAfter = Math.Max(0, configuration.GetValue("Architecture:StaleAfterMinutes", 0));
        if (state.Snapshot is { } snapshot && staleAfter > 0 && DateTimeOffset.UtcNow - snapshot.CapturedAt > TimeSpan.FromMinutes(staleAfter))
            reasons.Add($"The snapshot is older than {staleAfter} minute(s).");
        if (refresh.LastCaptureFailed)
            reasons.Add("The last Refresh Azure failed.");
        return Task.FromResult(reasons.Count == 0
            ? HealthCheckResult.Healthy(data: data)
            : HealthCheckResult.Degraded(string.Join(" ", reasons), data: data));
    }

    public static void Map(WebApplication app) => app.MapHealthChecks(Path, new HealthCheckOptions
    {
        ResponseWriter = async (context, report) =>
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            var entry = report.Entries.Values.FirstOrDefault();
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                status = report.Status.ToString(),
                reason = entry.Description,
                snapshotCapturedAt = entry.Data?.GetValueOrDefault("snapshotCapturedAt")
            }, JsonSerializerOptions.Web));
        }
    }).AllowAnonymous();
}
