using System.Text.Json;

namespace AzureArchitecture.Topology;

public static class SnapshotFile
{
    public static async Task PublishAsync(string path, AzureSnapshot snapshot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, snapshot, AzureSnapshot.Json, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await FileReplace.MoveAsync(temporary, path, cancellationToken);
        }
        finally
        {
            FileReplace.DeleteQuietly(temporary);
        }
    }

    // Reads the current schema, upgrades version 1 to 5 captures, and rejects anything inconsistent.
    public static async Task<AzureSnapshot> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 128 }, cancellationToken);
        var snapshot = Upgrade(document.RootElement);
        return snapshot is not null && snapshot.IsValid() ? snapshot : throw new InvalidDataException("Unsupported snapshot.");
    }

    private static AzureSnapshot? Upgrade(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var versionValue) ||
            !versionValue.TryGetInt32(out var version))
            return null;
        if (version == AzureSnapshot.CurrentVersion)
            return root.Deserialize<AzureSnapshot>(AzureSnapshot.Json);
        // Version 3 added optional resource settings and costs, version 4 optional Azure recommendations and a change
        // log, version 5 optional Application Insights calls, and version 6 the parts a capture couldn't read, so
        // earlier captures read as ones without them.
        if (version is 2 or 3 or 4 or 5)
            return root.Deserialize<AzureSnapshot>(AzureSnapshot.Json) is { } previous
                ? previous with
                {
                    Version = AzureSnapshot.CurrentVersion, Costs = version == 2 ? null : previous.Costs,
                    Recommendations = version >= 4 ? previous.Recommendations : null,
                    ChangeLog = version >= 4 ? previous.ChangeLog : null,
                    Telemetry = version >= 5 ? previous.Telemetry : null,
                    Gaps = null
                } : null;
        if (version != 1 || root.Deserialize<LegacySnapshot>(AzureSnapshot.Json) is not { } legacy ||
            legacy.Groups is null || string.IsNullOrWhiteSpace(legacy.SubscriptionId))
            return null;

        return new AzureSnapshot(AzureSnapshot.CurrentVersion, legacy.CapturedAt,
            [new SubscriptionInfo(legacy.SubscriptionId, legacy.Subscription ?? "")],
            legacy.Groups.Select(group => group is null ? null! : new ResourceGroup(group.Name, group.Location, legacy.SubscriptionId))
                .ToArray(),
            legacy.Resources!, legacy.Connections!, legacy.Notices!);
    }

    private sealed record LegacySnapshot(DateTimeOffset CapturedAt, string? Subscription, string? SubscriptionId,
        LegacyGroup[]? Groups, TopologyResource[]? Resources, Connection[]? Connections, string[]? Notices);

    private sealed record LegacyGroup(string Name, string Location);
}
