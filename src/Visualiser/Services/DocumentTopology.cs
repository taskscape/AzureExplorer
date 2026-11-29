using System.Security.Cryptography;
using System.Text;
using AzureArchitecture.Topology;

namespace AzureArchitecture.Visualiser.Services;

internal sealed record DocumentEvidence(string File, string Quote);
internal sealed record DocumentGroup(string Key, string Name, string Scope, DocumentEvidence? Evidence);
internal sealed record DocumentResource(TopologyResource Resource, DocumentEvidence Evidence);

internal sealed record DocumentTopology(DocumentGroup[] Groups, DocumentResource[] Resources, Connection[] Links)
{
    public static DocumentTopology Empty { get; } = new([], [], []);
    public static DocumentGroup Ungrouped { get; } = new("documentation:group:external", "External systems", "", null);

    public static DocumentTopology Merge(IEnumerable<DocumentTopology> results)
    {
        var entries = results.ToArray();
        return new DocumentTopology(
            entries.SelectMany(result => result.Groups).DistinctBy(group => group.Key, StringComparer.OrdinalIgnoreCase).ToArray(),
            entries.SelectMany(result => result.Resources)
                .DistinctBy(entry => entry.Resource.Id, StringComparer.OrdinalIgnoreCase).ToArray(),
            entries.SelectMany(result => result.Links).DistinctBy(link =>
                (link.From.ToUpperInvariant(), link.To.ToUpperInvariant(), link.Kind,
                    link.Channel.ToUpperInvariant(), link.Document, link.Evidence)).ToArray());
    }

    public static string GroupKey(string name, string scope) => Key("group", scope, name);
    public static string ResourceKey(string name, string group) => Key("resource", group, name);

    private static string Key(string kind, string scope, string name)
    {
        var identity = string.Join('\0', scope.ToUpperInvariant(), name.ToUpperInvariant());
        return $"documentation:{kind}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
    }
}
