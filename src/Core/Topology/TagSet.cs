using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzureArchitecture.Topology;

// A case-insensitive, sorted set of names and string values with value equality, so snapshot records stay
// comparable after a JSON round trip. Tags and captured resource settings both use it.
public abstract class NameValueSet : IReadOnlyDictionary<string, string>
{
    private readonly SortedDictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

    protected NameValueSet(IEnumerable<KeyValuePair<string, string>> entries)
    {
        foreach (var (key, value) in entries)
            values[key] = value;
    }

    public string this[string key] => values[key];
    public IEnumerable<string> Keys => values.Keys;
    public IEnumerable<string> Values => values.Values;
    public int Count => values.Count;
    public bool ContainsKey(string key) => values.ContainsKey(key);
    public bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    public string? GetValueOrDefault(string key) => values.TryGetValue(key, out var value) ? value : null;
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override bool Equals(object? obj) => obj is NameValueSet other && other.GetType() == GetType() && other.Count == Count &&
        values.All(entry => other.TryGetValue(entry.Key, out var value) && value.Equals(entry.Value, StringComparison.Ordinal));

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

    public override string ToString() => string.Join(", ", values.Select(entry => $"{entry.Key}={entry.Value}"));
}

public interface INameValueSet<TSelf> where TSelf : NameValueSet, INameValueSet<TSelf>
{
    static abstract TSelf Create(IEnumerable<KeyValuePair<string, string>> entries);
}

// Azure tag names are case-insensitive.
[JsonConverter(typeof(NameValueSetJsonConverter<TagSet>))]
public sealed class TagSet(IEnumerable<KeyValuePair<string, string>> tags) : NameValueSet(tags), INameValueSet<TagSet>
{
    public static TagSet Create(IEnumerable<KeyValuePair<string, string>> entries) => new(entries);

    public static TagSet? From(JsonElement tags, TagFilter filter)
    {
        if (tags.ValueKind != JsonValueKind.Object || filter.IsEmpty)
            return null;
        var selected = tags.EnumerateObject()
            .Where(tag => tag.Value.ValueKind == JsonValueKind.String && filter.Includes(tag.Name))
            .Select(tag => KeyValuePair.Create(tag.Name, tag.Value.GetString()!)).ToArray();
        return selected.Length == 0 ? null : new TagSet(selected);
    }
}

public sealed class NameValueSetJsonConverter<T> : JsonConverter<T> where T : NameValueSet, INameValueSet<T>
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(ref reader, options) is { Count: > 0 } entries ? T.Create(entries) : null;

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (key, entry) in value)
            writer.WriteString(key, entry);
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
