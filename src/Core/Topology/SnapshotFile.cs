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
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Reads the current schema, upgrades a version 1 single-subscription capture, and rejects anything inconsistent.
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
