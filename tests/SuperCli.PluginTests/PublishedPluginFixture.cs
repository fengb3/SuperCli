using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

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
    // Retain the audit after the per-run package cache and publish trees are removed.
    public readonly string Evidence = Path.Combine(Path.GetTempPath(), "supercli-packages-" + Guid.NewGuid().ToString("N") + ".jsonl");
    private static readonly object EvidenceLock = new();

    public PublishedPluginFixture()
    {
        Directory.CreateDirectory(Feed);
        var config = XDocument.Load(Path.Combine(Repository, "tests", "PluginFixtures", "NuGet.fixture.config"));
        if (Environment.GetEnvironmentVariable("SUPERCLI_TEST_DEPENDENCY_SOURCE") is { Length: > 0 } dependencySource)
            config.Descendants("add").Single(e => (string?)e.Attribute("key") == "dependencies").SetAttributeValue("value", dependencySource);
        config.Save(Path.Combine(Root, "NuGet.Config"));
        Record(Evidence, new { config = config.ToString(), cache = Path.Combine(Root, "packages") });
        File.WriteAllText(Path.Combine(Root, "evidence-path.txt"), Evidence);
        File.WriteAllText(Path.Combine(Root, "Directory.Build.props"), $"""
            <Project><PropertyGroup>
              <SuperCliVersion>{Version}</SuperCliVersion>
              <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
            </PropertyGroup></Project>
            """);
        packages = new Lazy<bool>(() =>
        {
            DotNet(Root, "--info").EnsureSuccess();
            foreach (var name in new[] { "SuperCli", "SuperCli.PluginSdk" })
            {
                var project = Path.Combine(Repository, "src", name, name + ".csproj");
                Assert.True(File.Exists(project), $"Package project is missing: {project}");
                RunDotNet(Repository, Root, "pack", project, "-c", "Release", "-o", Feed, "-p:PackageVersion=" + Version).EnsureSuccess();
                var file = Path.Combine(Feed, $"{name}.{Version}.nupkg");
                Record(Evidence, new { file, Version, Rid, sha256 = Hash(file) });
            }
            return true;
        });
    }

    public string CreateProject(string fixture = "MathExtras")
    {
        _ = packages.Value;
        var project = Directory.CreateDirectory(Path.Combine(Root, Guid.NewGuid().ToString("N")[..8], fixture)).FullName;
        if (fixture is "Host" or "WorkerHost" or "ExporterA" or "ExporterB")
        {
            var contracts = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "ServiceContracts"));
            foreach (var source in Directory.GetFiles(Path.Combine(Repository, "tests", "PluginFixtures", "ServiceContracts")))
                File.Copy(source, Path.Combine(contracts.FullName, Path.GetFileName(source)));
        }
        foreach (var file in Directory.GetFiles(Path.Combine(Repository, "tests", "PluginFixtures", fixture)))
            File.Copy(file, Path.Combine(project, Path.GetFileName(file)));
        return project;
    }

    public static ProcessResult DotNet(string workingDirectory, params string[] arguments)
    {
        var folder = new DirectoryInfo(workingDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "evidence-path.txt"))) folder = folder.Parent;
        return RunDotNet(workingDirectory, folder?.FullName, arguments);
    }

    private static ProcessResult RunDotNet(string workingDirectory, string? round, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") {
            WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["DOTNET_CLI_FORCE_UTF8"] = "1";
        if (round != null && arguments[0] != "pack")
        {
            start.Environment["NUGET_PACKAGES"] = Path.Combine(round, "packages");
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        }
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(600_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet {string.Join(' ', arguments)} timed out.");
        }
        var result = new ProcessResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        if (round != null) Record(File.ReadAllText(Path.Combine(round, "evidence-path.txt")), new { workingDirectory, arguments, result });
        return result;
    }

    public void VerifyRestoredCandidates(string project, params string[] packageNames)
    {
        using var assets = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project, "obj", "project.assets.json")));
        var folder = assets.RootElement.GetProperty("packageFolders").EnumerateObject().First();
        Assert.Equal(Path.Combine(Root, "packages"), Path.TrimEndingDirectorySeparator(folder.Name));
        foreach (var name in packageNames)
        {
            Assert.True(assets.RootElement.GetProperty("libraries").TryGetProperty($"{name}/{Version}", out _));
            var cached = Path.Combine(folder.Name, name.ToLowerInvariant(), Version);
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(cached, ".nupkg.metadata")));
            Assert.Equal(Feed, metadata.RootElement.GetProperty("source").GetString());
            var file = $"{name}.{Version}.nupkg";
            Assert.Equal(Hash(Path.Combine(Feed, file)), Hash(Path.Combine(cached, file.ToLowerInvariant())));
        }
    }

    public Dictionary<string, string> Snapshot(string stage, params string[] files)
    {
        var hashes = files.ToDictionary(f => f, Hash);
        Record(Evidence, new { stage, hashes });
        return hashes;
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void Record(string file, object value)
    {
        lock (EvidenceLock) File.AppendAllText(file, JsonSerializer.Serialize(value) + Environment.NewLine);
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
            foreach (var skill in new[] { "supercli", "supercli-plugin-sdk" })
            {
                var link = new DirectoryInfo(Path.Combine(directory, "skills", skill));
                if (link.LinkTarget != null) link.Delete();
            }
        }
        Directory.Delete(Root, recursive: true);
    }
}
