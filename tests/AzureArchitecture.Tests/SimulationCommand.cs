using System.Diagnostics;
using AzureArchitecture.Tests.Simulation;

namespace AzureArchitecture.Tests;

internal static class SimulationCommand
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["install-chromium"])
        {
            Environment.SetEnvironmentVariable("PLAYWRIGHT_SKIP_BROWSER_GC", "1");
            return Microsoft.Playwright.Program.Main(["install", "--only-shell", "chromium"]);
        }

        if (args is ["serve", var portText, ..] && int.TryParse(portText, out var port) && port is >= 1 and <= 65535 &&
            (args.Length == 2 || args is [_, _, "--open-browser"]))
        {
            await using var host = await SimulationHost.StartAsync(port, CancellationToken.None, seedHistory: true);
            Console.WriteLine($"Northstar simulated Azure and document topology is ready at {host.Address}");
            Console.WriteLine("Press Ctrl+C to stop the visualiser.");
            if (args.Length == 3)
                Process.Start(new ProcessStartInfo(host.Address) { UseShellExecute = true })?.Dispose();
            await host.WaitForShutdownAsync();
            return 0;
        }

        Console.Error.WriteLine("Usage: serve <port> [--open-browser] | install-chromium");
        return 2;
    }
}
