using System.Runtime.InteropServices;
using System.Text.Json;
using static SuperCli.PluginTests.PublishedPluginFixture;

namespace SuperCli.PluginTests;

// New processes own each Native AOT runtime and release their native modules on exit.
[Collection("Published plugins")]
public sealed class NativePluginExecutorTests(NativeProbeFixture fixture) : IClassFixture<NativeProbeFixture>
{
    [Fact]
    public void AverageWritesToRedirectedStdout()
    {
        var result = fixture.Run("calc", "average", "--x", "2", "--y", "4");
        result.EnsureSuccess();
        Assert.Equal("3", result.Stdout.Trim());
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public void PreCancelledCommandDoesNotStart()
    {
        var result = fixture.Run("pre-cancel", "calc", "wait");
        Assert.Equal(130, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public void ConcurrentFirstUseIsolatesCancellationAndReusesLibrary()
    {
        var result = fixture.Run("concurrent", fixture.NewDirectory());
        result.EnsureSuccess();
        Assert.Equal(["ready", "ready", "first=130", "second=0", "3", "third=0", "cache=1"],
            result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public void ParseAndBusinessExitAreReportedExactlyOnce()
    {
        var invalid = fixture.Run("calc", "average", "--x", "1");
        Assert.Equal(1, invalid.ExitCode);
        Assert.Equal("Required argument '--y' was not provided.", invalid.Stderr.Trim());

        var exit = fixture.Run("calc", "exit", "--code", "23");
        Assert.Equal(23, exit.ExitCode);
        Assert.Equal("Requested exit", exit.Stderr.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadErrorsIdentifyPluginAndLibrary(bool corrupt)
    {
        var (manifest, library) = fixture.CopyManifest();
        if (corrupt) File.WriteAllText(library, "invalid native library");
        else
        {
            var systemLibrary = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "version.dll")
                : Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),
                    OperatingSystem.IsMacOS() ? "libclrjit.dylib" : "libclrjit.so");
            File.Copy(systemLibrary, library, overwrite: true);
        }
        var result = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("MathExtras", result.Stderr);
        Assert.Contains(library, result.Stderr);
        Assert.Contains(corrupt ? "load" : "supercli_execute_v1", result.Stderr);
        Assert.Single(result.Stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void FailedLoadIsReusedUntilNextProcess()
    {
        var (manifest, library) = fixture.CopyManifest();
        File.WriteAllText(library, "invalid native library");
        var retry = fixture.Invoke(manifest, "retry", fixture.Plugin.Value.Library, library);
        retry.EnsureSuccess();
        Assert.Equal(["before=1", "after=1"],
            retry.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        var restarted = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        restarted.EnsureSuccess();
        Assert.Equal("3", restarted.Stdout.Trim());
    }

    [Fact]
    public void DifferentPublishedBinaryRejectsManifestFingerprint()
    {
        var (manifest, library) = fixture.CopyManifest();
        var other = fixture.Publish("DifferentMath");
        File.Copy(other.Library, library, overwrite: true);
        var result = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Plugin 'DifferentMath' command 'calc average' failed: Plugin catalog fingerprint does not match the request.",
            result.Stderr.Trim());
    }
}

public sealed class NativeProbeFixture
{
    private readonly PublishedPluginFixture packages;
    private readonly Lazy<string> probe;
    internal readonly Lazy<(string Manifest, string Library)> Plugin;

    public NativeProbeFixture(PublishedPluginFixture packages)
    {
        this.packages = packages;
        probe = new Lazy<string>(() =>
        {
            var project = packages.CreateProject("AbiProbe");
            var output = Path.Combine(project, "out");
            DotNet(project, "build", "-c", "Release", "-o", output).EnsureSuccess();
            return Path.Combine(output, "AbiProbe.dll");
        });
        Plugin = new Lazy<(string, string)>(() => Publish("MathExtras"));
    }

    internal string NewDirectory() => Directory.CreateDirectory(Path.Combine(packages.Root, Path.GetRandomFileName())).FullName;

    internal (string Manifest, string Library) Publish(string id)
    {
        var project = packages.CreateProject();
        var output = Path.Combine(project, "publish");
        DotNet(project, "publish", "-c", "Release", "-r", packages.Rid, "-o", output,
            "-p:SuperCliInstallSkill=false", "-p:SuperCliPluginId=" + id).EnsureSuccess();
        var manifest = Path.Combine(output, "MathExtras.supercli.json");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var library = json.RootElement.GetProperty("library").GetString()!;
        return (manifest, Path.Combine(output, library));
    }

    internal (string Manifest, string Library) CopyManifest()
    {
        var directory = NewDirectory();
        var (manifest, library) = Plugin.Value;
        var copy = Path.Combine(directory, Path.GetFileName(manifest));
        File.Copy(manifest, copy);
        return (copy, Path.Combine(directory, Path.GetFileName(library)));
    }

    internal ProcessResult Invoke(string manifest, params string[] command) =>
        DotNet(packages.Root, [probe.Value, manifest, .. command]);

    internal ProcessResult Run(params string[] command) => Invoke(Plugin.Value.Manifest, command);
}
