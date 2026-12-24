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
        else CopyLibraryWithoutEntry(library);
        var result = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("MathExtras", result.Stderr);
        Assert.Contains(library, result.Stderr);
        Assert.Contains(corrupt ? "load" : "supercli_connect_v2", result.Stderr);
        Assert.Single(result.Stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private static void CopyLibraryWithoutEntry(string library)
    {
        var systemLibrary = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "version.dll")
            : Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),
                OperatingSystem.IsMacOS() ? "libclrjit.dylib" : "libclrjit.so");
        File.Copy(systemLibrary, library, overwrite: true);
    }

    [Fact]
    public void RepeatedMissingEntryKeepsOneProcessOwnedModule()
    {
        var (manifest, library) = fixture.CopyManifest();
        CopyLibraryWithoutEntry(library);
        var result = fixture.Invoke(manifest, "missing-entry", library);
        result.EnsureSuccess();
        Assert.Equal(["first=1", "second=1", "sameMapping=True", "cache=1"],
            result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        var errors = result.Stderr.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, errors.Length);
        Assert.All(errors, message => Assert.Contains("supercli_connect_v2", message));
    }

    [Fact]
    public void FailedLoadCanRetryAfterRepair()
    {
        var (manifest, library) = fixture.CopyManifest();
        File.WriteAllText(library, "invalid native library");
        var retry = fixture.Invoke(manifest, "retry", fixture.Plugin.Value.Library, library);
        retry.EnsureSuccess();
        Assert.Equal(["before=1", "3", "after=0"],
            retry.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        var restarted = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        restarted.EnsureSuccess();
        Assert.Equal("3", restarted.Stdout.Trim());
    }

    [Fact]
    public void SeparateApplicationsConfigureIndependentRootsAndRetryFailedDeclarationChecks()
    {
        var marker = Path.Combine(fixture.NewDirectory(), "enable");
        var plugin = fixture.Publish("Roots", $$"""
            using SuperCli;
            using SuperCli.Attributes;
            using Microsoft.Extensions.DependencyInjection;
            public interface IState { int Next(); }
            public sealed class State : IState, IAsyncDisposable
            {
                private int calls;
                public int Next() => ++calls;
                public ValueTask DisposeAsync() { Console.WriteLine("closed " + calls); return ValueTask.CompletedTask; }
            }
            namespace SuperCli
            {
                internal static partial class PluginServices
                {
                    static partial void Configure(IServiceCollection services)
                    {
                        services.AddSingleton<State>();
                        if (File.Exists({{Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(marker, true)}}))
                            services.ExportSingleton<IState>(s => s.GetRequiredService<State>());
                    }
                }
            }
            [Command("state")]
            public class Counter(State state)
            {
                [Command("next")] public void Next(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = state.Next();
            }
            """);
        var result = fixture.Invoke(plugin.Manifest, "roots", marker);
        result.EnsureSuccess();
        Assert.Equal(["skipped=1", "first=1", "again=2", "second=1", "closed 2", "survives=2", "closed 2"],
            result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Provider 'Roots'", result.Stderr);
        Assert.Contains("IState", result.Stderr);
    }

    [Fact]
    public void DifferentPublishedBinaryRejectsManifestFingerprint()
    {
        var (manifest, library) = fixture.CopyManifest();
        var other = fixture.Publish("DifferentMath");
        File.Copy(other.Library, library, overwrite: true);
        var result = fixture.Invoke(manifest, "calc", "average", "--x", "2", "--y", "4");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("catalog fingerprint mismatch", result.Stderr);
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

    internal (string Manifest, string Library) Publish(string id, string? additionalSource = null)
    {
        var project = packages.CreateProject();
        if (additionalSource != null) File.WriteAllText(Path.Combine(project, "State.cs"), additionalSource);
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
