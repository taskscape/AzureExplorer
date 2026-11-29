using System.Text.Json;

namespace AzureArchitecture.Tests.Simulation;

internal static class FixtureFiles
{
    public static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static JsonElement ReadJson(string relativePath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, relativePath)));
        return document.RootElement.Clone();
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("azure-topology-simulation-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
