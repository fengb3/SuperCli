using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SuperCli.PluginTests;

[CollectionDefinition("Published plugins")]
public sealed class PublishedPluginCollection : ICollectionFixture<PublishedPluginFixture>;

public sealed class PublishedPluginFixture : IDisposable
{
    public static readonly string Repository = FindRepository();
    public readonly string Root = Directory.CreateTempSubdirectory("sc-").FullName;
    public readonly string Version = "0.0.0-local." + Guid.NewGuid().ToString("N");
    public string Feed => Path.Combine(Root, "feed");
    public string Rid => RuntimeInformation.RuntimeIdentifier;
    private readonly Lazy<bool> packages;

    public PublishedPluginFixture()
    {
        Directory.CreateDirectory(Feed);
        File.WriteAllText(Path.Combine(Root, "Directory.Build.props"), $"""
            <Project><PropertyGroup>
              <SuperCliVersion>{Version}</SuperCliVersion>
              <RestoreAdditionalProjectSources>{System.Security.SecurityElement.Escape(Feed)}</RestoreAdditionalProjectSources>
            </PropertyGroup></Project>
            """);
        packages = new Lazy<bool>(() =>
        {
            foreach (var name in new[] { "SuperCli", "SuperCli.PluginSdk" })
            {
                var project = Path.Combine(Repository, "src", name, name + ".csproj");
                Assert.True(File.Exists(project), $"Package project is missing: {project}");
                DotNet(Repository, "pack", project, "-c", "Release", "-o", Feed, "-p:PackageVersion=" + Version).EnsureSuccess();
            }
            return true;
        });
    }

    public string CreateProject(string fixture = "MathExtras")
    {
        _ = packages.Value;
        var project = Directory.CreateDirectory(Path.Combine(Root, Guid.NewGuid().ToString("N")[..8], fixture)).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(Repository, "tests", "PluginFixtures", fixture)))
            File.Copy(file, Path.Combine(project, Path.GetFileName(file)));
        return project;
    }

    public static ProcessResult DotNet(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") {
            WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(600_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet {string.Join(' ', arguments)} timed out.");
        }
        return new(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr)
    {
        public void EnsureSuccess() => Assert.True(ExitCode == 0, Stdout + Stderr);
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "SuperCli.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Cannot find SuperCli.slnx.");
    }

    public void Dispose()
    {
        // Unlink the skill junctions while their targets still exist (Windows).
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var directory in Directory.EnumerateDirectories(Root, ".claude", options))
        {
            var link = new DirectoryInfo(Path.Combine(directory, "skills", "supercli-plugin-sdk"));
            if (link.LinkTarget != null) link.Delete();
        }
        Directory.Delete(Root, recursive: true);
    }
}
