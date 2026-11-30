using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace AzureArchitecture.Visualiser.Services;

internal sealed record ArchitectureDocument(string Name, string Text);

internal static class ArchitectureDocumentReader
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".rst", ".adoc", ".json", ".yaml", ".yml", ".xml",
        ".csv", ".bicep", ".tf", ".mmd", ".puml", ".docx"
    };

    public static async Task<(ArchitectureDocument[] Documents, string? Notice, bool RetryRequired)> ReadAsync(
        string directory, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
            return ([], null, false);

        var documents = new List<ArchitectureDocument>();
        var skipped = 0;
        var retryRequired = false;
        var files = Supported(directory);

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (documents.Count >= 100 || new FileInfo(path).Length > 256 * 1024)
                {
                    skipped++;
                    continue;
                }

                var content = Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase)
                    ? ReadWord(path) : await File.ReadAllTextAsync(path, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content) && !content.Contains('\0'))
                    documents.Add(new ArchitectureDocument(Path.GetRelativePath(directory, path), content));
                else
                    skipped++;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or XmlException or UnauthorizedAccessException)
            {
                skipped++;
                retryRequired |= error is IOException or UnauthorizedAccessException;
            }
        }

        return (documents.ToArray(), skipped == 0 ? null : $"{skipped} document(s) skipped. Check format, access and size.", retryRequired);
    }

    // Identifies the supported files by path, size and last write, so unchanged documentation is not read again.
    public static string? Stamp(string directory)
    {
        if (!Directory.Exists(directory))
            return null;
        var stamp = new System.Text.StringBuilder();
        foreach (var path in Supported(directory))
        {
            var file = new FileInfo(path);
            stamp.Append(path).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp.ToString())));
    }

    private static IEnumerable<string> Supported(string directory) => Directory.EnumerateFiles(directory, "*", new EnumerationOptions
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden
    }).Where(path => Extensions.Contains(Path.GetExtension(path))).Order(StringComparer.OrdinalIgnoreCase);

    private static string ReadWord(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry("word/document.xml");
        if (entry is null || entry.Length > 1024 * 1024)
            throw new InvalidDataException("Unsupported Word document.");

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 1024 * 1024
        });
        XNamespace ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var document = XDocument.Load(reader);
        return string.Join('\n', document.Descendants(ns + "p")
            .Select(paragraph => string.Concat(paragraph.Descendants(ns + "t").Select(run => run.Value))));
    }
}
