using System.Diagnostics;
using System.Text;

namespace SuperCli.IntegrationTests;

public record CliResult(string Stdout, string Stderr, int ExitCode);

public static class CliRunner
{
    private static readonly string ExePath = FindDemoExe();

    private static string FindDemoExe()
    {
        // Tests run from bin/Debug/net10.0 — navigate up to find Demo build output
        var testDir = AppContext.BaseDirectory;
        var repoRoot = Path.GetFullPath(Path.Combine(testDir, "..", "..", "..", "..", ".."));
        var exePath = Path.Combine(repoRoot, "demo", "SuperCli.Demo", "bin", "Debug", "net10.0", "SuperCli.Demo.exe");

        if (!File.Exists(exePath))
            throw new FileNotFoundException($"Demo exe not found at {exePath}. Build the solution first.");

        return exePath;
    }

    public static async Task<CliResult> RunAsync(params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ExePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(ExePath)!
        };

        foreach (var arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new CliResult(stdout, stderr, process.ExitCode);
    }
}
