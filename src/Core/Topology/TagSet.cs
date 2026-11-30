using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

// Azure tag names are case-insensitive. Value equality keeps snapshot records comparable after a round trip.
[JsonConverter(typeof(TagSetJsonConverter))]
public sealed class TagSet : IReadOnlyDictionary<string, string>, IEquatable<TagSet>
{
    private readonly SortedDictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

    public TagSet(IEnumerable<KeyValuePair<string, string>> tags)
    {
        foreach (var (key, value) in tags)
            values[key] = value;
    }

    public static TagSet? From(JsonElement tags, TagFilter filter)
    {
        if (tags.ValueKind != JsonValueKind.Object || filter.IsEmpty)
            return null;
        var selected = tags.EnumerateObject()
            .Where(tag => tag.Value.ValueKind == JsonValueKind.String && filter.Includes(tag.Name))
            .Select(tag => KeyValuePair.Create(tag.Name, tag.Value.GetString()!)).ToArray();
        return selected.Length == 0 ? null : new TagSet(selected);
    }

    public string this[string key] => values[key];
    public IEnumerable<string> Keys => values.Keys;
    public IEnumerable<string> Values => values.Values;
    public int Count => values.Count;
    public bool ContainsKey(string key) => values.ContainsKey(key);
    public bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(TagSet? other) => other is not null && other.Count == Count &&
        values.All(tag => other.TryGetValue(tag.Key, out var value) && value.Equals(tag.Value, StringComparison.Ordinal));

    public override bool Equals(object? obj) => Equals(obj as TagSet);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var (key, value) in values)
        {
            hash.Add(key, StringComparer.OrdinalIgnoreCase);
            hash.Add(value, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public override string ToString() => string.Join(", ", values.Select(tag => $"{tag.Key}={tag.Value}"));
}

public sealed class TagSetJsonConverter : JsonConverter<TagSet>
{
    public override TagSet? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(ref reader, options) is { Count: > 0 } tags ? new TagSet(tags) : null;

    public override void Write(Utf8JsonWriter writer, TagSet value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (key, tag) in value)
            writer.WriteString(key, tag);
        writer.WriteEndObject();
    }
}

// Tags can carry personal or commercial details, so only listed keys are captured unless "*" is configured.
public sealed class TagFilter
{
    private static readonly string[] DefaultKeys =
        ["environment", "env", "application", "app", "workload", "project", "service", "component", "tier", "team", "costcenter", "cost-center"];
    private readonly HashSet<string>? keys;

    private TagFilter(HashSet<string>? keys) => this.keys = keys;

    public static TagFilter Default { get; } = new(new HashSet<string>(DefaultKeys, StringComparer.OrdinalIgnoreCase));
    public static TagFilter All { get; } = new(null);
    public static TagFilter None { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public bool IsEmpty => keys is { Count: 0 };

    public bool Includes(string key) => keys is null || keys.Contains(key);

    // Accepts a comma-separated list, "*" for every tag, or "none". An empty value keeps the default list.
    public static TagFilter Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Default;
        var trimmed = value.Trim();
        if (trimmed == "*")
            return All;
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return None;
        return new TagFilter(trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }
}
