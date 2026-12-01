using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AzureArchitecture.Visualiser.Services;

// Saves structured model output under a hash of the endpoint and the exact request body. A change to the
// endpoint, model, prompt, schema, inventory shortlist or excerpt produces a different key, so only unchanged
// requests are answered from disk. A result from one provider or resource is never reused for another.
internal sealed class AnalysisCache(string folder, ILogger? logger = null)
{
    private readonly ILogger logger = logger ?? NullLogger.Instance;

    private const int Capacity = 1024;

    public static string Key(string endpoint, byte[] request) =>
        Convert.ToHexString(SHA256.HashData([.. System.Text.Encoding.UTF8.GetBytes(endpoint + "\n"), .. request]));

    public async Task<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathFor(key);
        try
        {
            var output = await File.ReadAllTextAsync(path, cancellationToken);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return output;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string key, string output, CancellationToken cancellationToken)
    {
        var path = PathFor(key);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(temporary, output, cancellationToken);
            await AzureArchitecture.Topology.FileReplace.MoveAsync(temporary, path, cancellationToken);
            Prune();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The analysis result is still used. The next analysis sends this request again.
            this.logger.LogWarning(error, "An analysis result could not be saved in {Folder}.", folder);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void Prune()
    {
        var files = new DirectoryInfo(folder).GetFiles("*.json");
        foreach (var file in files.OrderByDescending(file => file.LastWriteTimeUtc).Skip(Capacity))
            file.Delete();
    }

    private string PathFor(string key) => Path.Combine(folder, key + ".json");
}
