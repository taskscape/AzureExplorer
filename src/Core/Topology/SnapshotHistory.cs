using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzureArchitecture.Topology;

public sealed record SnapshotHistoryEntry(string Name, DateTimeOffset CapturedAt, string Fingerprint);

// Keeps earlier captures in a "history" folder beside the snapshot. A capture is archived only when its
// topology differs from the most recent archived capture, so repeated unchanged captures add nothing.
public static partial class SnapshotHistory
{
    public const string FolderName = "history";

    public static string FolderFor(string snapshotPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(snapshotPath))!, FolderName);

    public static async Task<bool> ArchiveAsync(string snapshotPath, AzureSnapshot snapshot, int keep,
        CancellationToken cancellationToken)
    {
        if (keep <= 0)
            return false;
        var fingerprint = Fingerprint(snapshot);
        if (List(snapshotPath).FirstOrDefault() is { } latest && latest.Fingerprint == fingerprint)
            return false;

        var folder = FolderFor(snapshotPath);
        var name = string.Create(CultureInfo.InvariantCulture,
            $"snapshot-{snapshot.CapturedAt.UtcDateTime:yyyyMMdd'T'HHmmssfff'Z'}-{fingerprint}.json");
        await SnapshotFile.PublishAsync(Path.Combine(folder, name), snapshot, cancellationToken);
        foreach (var stale in List(snapshotPath).Skip(keep))
            File.Delete(Path.Combine(folder, stale.Name));
        return true;
    }

    public static SnapshotHistoryEntry[] List(string snapshotPath)
    {
        var folder = FolderFor(snapshotPath);
        if (!Directory.Exists(folder))
            return [];
        return Directory.EnumerateFiles(folder, "snapshot-*.json")
            .Select(path => EntryName().Match(Path.GetFileName(path)))
            .Where(match => match.Success)
            .Select(match => new SnapshotHistoryEntry(match.Value,
                DateTimeOffset.ParseExact(match.Groups[1].Value, "yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), match.Groups[2].Value))
            .OrderByDescending(entry => entry.CapturedAt).ThenByDescending(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public static Task<AzureSnapshot> ReadAsync(string snapshotPath, string name, CancellationToken cancellationToken)
    {
        if (!EntryName().IsMatch(name))
            throw new InvalidDataException("Unknown snapshot history entry.");
        return SnapshotFile.ReadAsync(Path.Combine(FolderFor(snapshotPath), name), cancellationToken);
    }

    // Identifies the captured topology. The capture time and collection notices are excluded.
    public static string Fingerprint(AzureSnapshot snapshot) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { snapshot.Subscriptions, snapshot.Groups, snapshot.Resources, snapshot.Connections },
                AzureSnapshot.Json)))[..12].ToLowerInvariant();

    [GeneratedRegex(@"^snapshot-(\d{8}T\d{9}Z)-([0-9a-f]{12})\.json$")]
    private static partial Regex EntryName();
}
