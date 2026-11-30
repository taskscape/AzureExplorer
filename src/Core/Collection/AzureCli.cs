using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AzureArchitecture.Collector;

public sealed class AzureCli(ILogger? logger = null)
{
    private const int TimeoutSeconds = 75;
    private readonly string executable = FindExecutable();
    private readonly ILogger logger = logger ?? NullLogger.Instance;

    public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        // Only the command's first two words are logged. The rest can hold a query or a request body.
        var command = string.Join(' ', arguments.Take(2));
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
        var started = Stopwatch.GetTimestamp();
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException("Azure CLI could not start.", error);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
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
            AzureLog.CliTimedOut(this.logger, command, TimeoutSeconds);
            throw new InvalidOperationException($"Azure CLI {command} timed out.");
        }

        var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (process.ExitCode != 0)
        {
            // Only Azure's error code is kept from the CLI's error output, which can also name the signed-in account.
            var text = await errors;
            var code = AzureRequestException.ReadCliErrorCode(text);
            if (AzureSignInException.FromCliError(text) is { } signIn)
            {
                AzureLog.CliSignIn(this.logger, command, signIn.Message);
                throw signIn;
            }
            AzureLog.CliFailed(this.logger, command, process.ExitCode, elapsed, code);
            throw new AzureRequestException(
                $"Azure CLI {command} returned exit code {process.ExitCode}{(code is null ? "" : $" ({code})")}.",
                "Azure CLI", null, code, null, null, 1, transient: false);
        }
        AzureLog.CliCompleted(this.logger, command, elapsed);

        try
        {
            using var document = JsonDocument.Parse(await output, new JsonDocumentOptions { MaxDepth = 128 });
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"Azure CLI {command} returned invalid JSON.");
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
