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

    // A capture that missed parts of Azure because of throttling or an outage isn't archived: the next capture is likely
    // to read them, and an archived capture with holes would be offered as a baseline. It is still published and
    // compared, and its gaps keep the comparison from reporting what it missed as removed.
    public static async Task<bool> ArchiveAsync(string snapshotPath, AzureSnapshot snapshot, int keep,
        CancellationToken cancellationToken)
    {
        if (keep <= 0 || snapshot.Gaps?.Any(gap => gap.Transient) == true)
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
        // A file whose name looks like an entry but holds an impossible time, such as month 13, is ignored.
        return Directory.EnumerateFiles(folder, "snapshot-*.json")
            .Select(path => EntryName().Match(Path.GetFileName(path)))
            .Select(match => match.Success && DateTimeOffset.TryParseExact(match.Groups[1].Value, "yyyyMMdd'T'HHmmssfff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var captured)
                ? new SnapshotHistoryEntry(match.Value, captured, match.Groups[2].Value) : null)
            .OfType<SnapshotHistoryEntry>()
            .OrderByDescending(entry => entry.CapturedAt).ThenByDescending(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    public static Task<AzureSnapshot> ReadAsync(string snapshotPath, string name, CancellationToken cancellationToken)
    {
        if (!EntryName().IsMatch(name))
            throw new InvalidDataException("Unknown snapshot history entry.");
        return SnapshotFile.ReadAsync(Path.Combine(FolderFor(snapshotPath), name), cancellationToken);
    }

    // Identifies the captured topology. The capture time and collection notices are excluded. Azure treats resource IDs,
    // types, group names, locations and tag names as case-insensitive and can return them in a different case from one
    // capture to the next, so they are compared in lower case, as SnapshotDiff compares them. Otherwise a capture that
    // differs only in case would be archived as a changed topology and offered as the comparison baseline.
    // Observed calls are left out: they come and go with traffic, not with configuration.
    public static string Fingerprint(AzureSnapshot snapshot)
    {
        static string Lower(string? value) => value?.ToLowerInvariant() ?? "";
        static string[][]? Tags(TagSet? tags) => tags?.Select(tag => new[] { Lower(tag.Key), tag.Value }).ToArray();

        var topology = new
        {
            Subscriptions = snapshot.Subscriptions.Select(subscription => new
            {
                Id = Lower(subscription.Id), subscription.Name, TenantId = Lower(subscription.TenantId)
            }).OrderBy(subscription => subscription.Id, StringComparer.Ordinal),
            Groups = snapshot.Groups.Select(group => new
            {
                SubscriptionId = Lower(group.SubscriptionId), Name = Lower(group.Name), Location = Lower(group.Location), Tags = Tags(group.Tags)
            }).OrderBy(group => group.SubscriptionId, StringComparer.Ordinal).ThenBy(group => group.Name, StringComparer.Ordinal),
            Resources = snapshot.Resources.Select(resource => new
            {
                Id = Lower(resource.Id), Type = Lower(resource.Type), Group = Lower(resource.Group), Location = Lower(resource.Location),
                ParentId = resource.ParentId?.ToLowerInvariant(), resource.Kind, resource.Sku, resource.External,
                Tags = Tags(resource.Tags), resource.Settings
            }).OrderBy(resource => resource.Id, StringComparer.Ordinal),
            Connections = snapshot.Connections.Where(link => link.Source != EvidenceSource.Telemetry).Select(link => new
            {
                From = Lower(link.From), To = Lower(link.To), link.Kind, link.Channel, link.Source, link.Evidence, link.Document
            }).OrderBy(link => link.From, StringComparer.Ordinal).ThenBy(link => link.To, StringComparer.Ordinal)
                .ThenBy(link => link.Kind).ThenBy(link => link.Source).ThenBy(link => link.Channel, StringComparer.Ordinal)
                .ThenBy(link => link.Evidence, StringComparer.Ordinal).ThenBy(link => link.Document, StringComparer.Ordinal)
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(topology, AzureSnapshot.Json)))[..12]
            .ToLowerInvariant();
    }

    [GeneratedRegex(@"^snapshot-(\d{8}T\d{9}Z)-([0-9a-f]{12})\.json$")]
    private static partial Regex EntryName();
}
