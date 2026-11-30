using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AzureArchitecture.Collector;

public sealed class AzureCli
{
    private readonly string executable = FindExecutable();

    public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        arguments = [..arguments, "--output", "json", "--only-show-errors"];
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment.Remove("OPENAI_API_KEY");
        start.Environment["AZURE_CORE_COLLECT_TELEMETRY"] = "false";
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        if (OperatingSystem.IsWindows() &&
            (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            // The standard Windows MSI ships a Python entry point beside its batch wrapper.
            // Passing argv directly also avoids cmd.exe reparsing Azure resource names.
            // Isolated mode (-I) ignores PYTHONIOENCODING, so -X utf8 stops Python falling back to the ANSI code page.
            var python = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..", "python.exe"));
            if (!File.Exists(python))
                throw new InvalidOperationException("The Azure CLI batch launcher requires the standard Windows MSI installation.");
            start.FileName = python;
            foreach (var argument in new[] { "-X", "utf8", "-IBm", "azure.cli" })
                start.ArgumentList.Add(argument);
        }

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException("Azure CLI could not start.", error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Azure CLI {arguments[0]} {arguments[1]} timed out.");
        }

        if (process.ExitCode != 0)
            throw AzureSignInException.FromCliError(await errors) ??
                new InvalidOperationException($"Azure CLI {arguments[0]} {arguments[1]} returned exit code {process.ExitCode}.");

        try
        {
            using var document = JsonDocument.Parse(await output, new JsonDocumentOptions { MaxDepth = 128 });
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"Azure CLI {arguments[0]} {arguments[1]} returned invalid JSON.");
        }
    }

    private static string FindExecutable()
    {
        var candidates = OperatingSystem.IsWindows() ? new[] { "az.exe", "az.cmd", "az.bat" } : ["az"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            foreach (var candidate in candidates)
            {
                var path = Path.Combine(directory.Trim('"'), candidate);
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }
        }

        throw new InvalidOperationException("Azure CLI was not found on PATH.");
    }
}
