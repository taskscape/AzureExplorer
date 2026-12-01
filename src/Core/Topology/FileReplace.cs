namespace AzureArchitecture.Topology;

// Moves a finished temporary file over its destination. On Windows, antivirus scanners, the search indexer, backup
// tools and editors can hold a file open for a moment, which makes replacing it fail with a sharing violation or
// access denied. The move is tried a few more times before that failure is reported.
public static class FileReplace
{
    private static readonly TimeSpan[] Pauses =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1000)];

    public static async Task MoveAsync(string source, string destination, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception error) when (attempt < Pauses.Length && Blocked(error))
            {
                await Task.Delay(Pauses[attempt], cancellationToken);
            }
        }
    }

    // Deletes a leftover temporary file without hiding the error that left it behind.
    public static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33), or access denied while another process has the file open.
    private static bool Blocked(Exception error) =>
        error is UnauthorizedAccessException || error is IOException && (error.HResult & 0xFFFF) is 32 or 33;
}
