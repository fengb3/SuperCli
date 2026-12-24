using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using SuperCli.Exceptions;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class PluginHostTests : IDisposable
{
    private const string Entry = """
        using System;
        using System.Threading.Tasks;
        using SuperCli;
        namespace Sample;
        public static class Entry
        {
            public static Func<string[], Task<int>> Build(string? path)
            {
                var builder = CliApplication.CreateBuilder();
                if (path != null) builder.LoadPlugin(path);
                return builder.Build().RunAsync;
            }
        }
        """;
    private const string Local = """
        using SuperCli.Attributes;
        namespace Sample;
        [Command("calc")] public class Calculator
        {
            [Command("number")] public void Number(int x, SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = x;
        }
        """;
    internal const string Globals = """
        using SuperCli.Attributes;
        namespace Sample;
        [GlobalOptions] public class Options
        {
            [Option("--profile", ShortName="-p")] public string Profile { get; set; }
            [Option("--count")] public int? Count { get; set; }
        }
        """;
    private const string Scoped = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using SuperCli;
        using SuperCli.Attributes;
        using SuperCli.Exceptions;
        namespace Sample;
        public class Filter(CommandExecuteContext scoped) : ICommandFilter
        {
            public async Task HandleAsync(CommandExecuteContext ctx, Func<CommandExecuteContext,Task> next)
            {
                if (!ReferenceEquals(scoped, ctx) || ctx.Items.Count != 0) throw new Exception("Invalid scope");
                ctx.Items["filter"] = "called";
                await next(ctx);
            }
        }
        [Command("scope"), CommandFilter<Filter>]
        public class Commands(CommandExecuteContext ctx, Options opts, IOutput output)
        {
            private static CancellationToken prior;
            [Command("show")] public void Show([Argument] string value, CancellationToken ct)
            {
                Console.WriteLine($"{opts.Profile}/{opts.Count}/{output.Format}/{ctx.Items["filter"]}/{value.Length}/{ct.CanBeCanceled}/{ct == prior}");
                prior = ct;
            }
            [Command("quiet")] public void Quiet() => throw new CommandExitException(23);
            [Command("exit")] public void Exit() => throw new CommandExitException(24, "业务错误");
        }
        """;
    private static readonly Lazy<Func<string?, Func<string[], Task<int>>>> Required = new(() => Compile(Entry, Local, Globals, Scoped));
    private static readonly Lazy<Func<string?, Func<string[], Task<int>>>> Plain = new(() => Compile(Entry, Local));
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("supercli-中文-");

    private static Func<string?, Func<string[], Task<int>>> Compile(params string[] source) =>
        new GeneratorFixture(source, version: "1.2.3").Emit().GetType("Sample.Entry")!.GetMethod("Build")!
            .CreateDelegate<Func<string?, Func<string[], Task<int>>>>();

    private void WritePlugin(params string[] command)
    {
        var manifest = new PluginManifest(2, 2, "Extra", RuntimeInformation.RuntimeIdentifier, "extra.dll", new string('a', 64), [],
            [new(command, "插件帮助", "", [])], [], []);
        File.WriteAllText(Path.Combine(directory.FullName, manifest.Library), "invalid native library");
        File.WriteAllText(Path.Combine(directory.FullName, "extra.supercli.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static async Task<(int Code, string Output, string Error)> Run(Func<string[], Task<int>> app, params string[] args)
    {
        var (stdout, stderr, culture, ui) = (Console.Out, Console.Error, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            Console.SetOut(output);
            Console.SetError(error);
            return (await app(args), output.ToString().Trim(), error.ToString().Trim());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    [Fact]
    public async Task EmptyHostAcceptsEmptyDirectory()
    {
        var app = Compile(Entry)(directory.FullName);
        var result = await Run(app);
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        Assert.Contains("Usage:", result.Output);
        Assert.DoesNotContain("Commands:", result.Output);
    }

    [Fact]
    public void ReferencedEmptyLibraryDoesNotIntroduceConsumerCompilerWarnings()
    {
        var auxiliary = new GeneratorFixture(["public class Auxiliary;"], assemblyName: "Auxiliary");
        var host = new GeneratorFixture([Entry, Local], dependencies: [auxiliary.Compilation.ToMetadataReference()]);
        Assert.DoesNotContain(host.Compilation.GetDiagnostics(), warning => warning.Id == "CS0436");
        Assert.DoesNotContain(auxiliary.Compilation.GetDiagnostics(), warning => warning.Id is "CS1522" or "CS1998");
    }

    [Fact]
    public async Task EmptyStartupUsesLibraryFactoryAndPluginEnabledBuilder()
    {
        var library = new GeneratorFixture([Local, """
            using SuperCli;
            public static class LibraryApp
            {
                public static CliApplication Create() => CliApplication.CreateBuilder().Build();
            }
            """], assemblyName: "CommandLibrary");
        var auxiliary = new GeneratorFixture(["public class Auxiliary;"], assemblyName: "Auxiliary");
        var startup = new GeneratorFixture(["""
            using System;
            using System.Threading.Tasks;
            using SuperCli;
            public static class Startup
            {
                public static Func<string[], Task<int>> Build(string path)
                {
                    if (path == null)
                    {
                        CliApplication app = LibraryApp.Create();
                        return app.RunAsync;
                    }
                    return CliApplication.CreateBuilder().LoadPlugin(path).Build().RunAsync;
                }
            }
            """], dependencies: [library.Compilation.ToMetadataReference(), auxiliary.Compilation.ToMetadataReference()]);
        var context = new AssemblyLoadContext("CommandLibrary host", isCollectible: true);
        try
        {
            library.Emit(context);
            var build = startup.Emit(context).GetType("Startup")!.GetMethod("Build")!
                .CreateDelegate<Func<string?, Func<string[], Task<int>>>>();
            Assert.DoesNotContain(startup.Compilation.GetDiagnostics(), d => d.Id == "CS0436");
            Assert.Equal((7, "", ""), await Run(build(null), "calc", "number", "--x", "7"));
            WritePlugin("calc", "extra");
            var app = build(directory.FullName);
            Assert.Equal((8, "", ""), await Run(app, "calc", "number", "--x", "8"));
            var help = await Run(app, "--help");
            Assert.Equal(0, help.Code);
            Assert.Contains("calc number", help.Output);
            Assert.Contains("calc extra", help.Output);

            var own = new GeneratorFixture([Entry, """
                using SuperCli.Attributes;
                namespace Launcher;
                [Command("own")] public class LocalCommand
                {
                    [Command("run")] public void Run(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = 9;
                }
                """], assemblyName: "OwnLauncher", dependencies: [library.Compilation.ToMetadataReference()]);
            var ownBuild = own.Emit(context).GetType("Sample.Entry")!.GetMethod("Build")!
                .CreateDelegate<Func<string?, Func<string[], Task<int>>>>();
            Assert.Equal((9, "", ""), await Run(ownBuild(directory.FullName), "own", "run"));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public async Task StaticCommandFlowsItsOwnScopedProviderAndChainAcrossAwait()
    {
        var assembly = new GeneratorFixture([Entry, """
            using System;
            using System.Threading.Tasks;
            using SuperCli.Attributes;
            [Command("scope")] public class Command(IServiceProvider provider)
            {
                public static Func<IServiceProvider, int> Check;
                [Command("check")] public async Task Run(SuperCli.CommandExecuteContext ctx)
                {
                    await Task.Yield();
                    ctx.ExitCode = Check(provider);
                }
            }
            """]).Emit();
        var build = assembly.GetType("Sample.Entry")!.GetMethod("Build")!.CreateDelegate<Func<string?, Func<string[],Task<int>>>>();
        var app = build(null);
        var chainIds = new HashSet<ulong>();
        assembly.GetType("Command")!.GetField("Check")!.SetValue(null, (Func<IServiceProvider, int>)(provider =>
        {
            var chain = Assert.IsType<PluginCallChain>(PluginCallChain.Current);
            Assert.Same(provider, chain.Services);
            Assert.True(chainIds.Add(chain.Id));
            return 19;
        }));
        Assert.Equal(19, await app(["scope", "check"]));
        Assert.Equal(19, await app(["scope", "check"]));
        Assert.Null(PluginCallChain.Current);
    }

    public interface ILegacyCommandDependency { }

    [Fact]
    public async Task LegacyCommandTreeCanUseABuilderWithServiceDeclarations()
    {
        WritePlugin("extra", "run");
        var builder = new CliApplicationBuilder().LoadPlugin(directory.FullName);
        builder.Services.ImportService<ILegacyCommandDependency>();
        builder.Services.ExportScoped<ILegacyCommandDependency>(_ => throw new Exception());
        await using var tree = builder.CreatePluginTree(() => new HostCommandCatalog("", "", [], [], []));
        Assert.Equal(CommandRouteKind.Plugin, tree!.Route(["extra", "run"]).Kind);
    }

    [Fact]
    public void ReferencedInternalApplicationDoesNotHideStartupServiceDeclarations()
    {
        var auxiliary = new GeneratorFixture(["public class Auxiliary;"], assemblyName: "Auxiliary");
        var startup = new GeneratorFixture(["""
            using SuperCli;
            public interface IWorker { void Run(); }
            public static class Startup
            {
                public static void Create()
                {
                    var builder = CliApplication.CreateBuilder();
                    builder.Services.ImportService<IWorker>();
                    builder.Build();
                }
            }
            """], assemblyName: "Launcher", dependencies: [auxiliary.Compilation.ToMetadataReference()]);
        startup.Emit().GetType("Startup")!.GetMethod("Create")!.CreateDelegate<Action>()();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task EmptyStartupWithServiceRegistrationsUsesReferencedCommandsAndItsOwnCatalog(bool direct, bool friend, bool validated)
    {
        var visibility = friend ? """[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Launcher")]""" : "";
        var library = new GeneratorFixture([Local, visibility], assemblyName: "CommandLibrary");
        var options = "new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = true }";
        var build = direct ? $"CliApplication.Build(builder{(validated ? ", " + options : "")})" : $"builder.Build({(validated ? options : "")})";
        var startup = new GeneratorFixture([$$"""
            using SuperCli;
            public interface IWorker { void Run(); }
            public static class Startup
            {
                public static System.Func<string[], System.Threading.Tasks.Task<int>> Create(bool register)
                {
                    var builder = CliApplication.CreateBuilder();
                    if (register) builder.Services.ImportService<IWorker>();
                    return {{build}}.RunAsync;
                }
            }
            """], assemblyName: "Launcher", dependencies: [library.Compilation.ToMetadataReference()]);
        Assert.DoesNotContain(startup.Compilation.GetDiagnostics(), d =>
            d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning &&
            d.Location.SourceTree?.FilePath.EndsWith("StartupBuild.g.cs", StringComparison.Ordinal) == true);
        var context = new AssemblyLoadContext("Startup service catalog", isCollectible: true);
        try
        {
            library.Emit(context);
            var create = startup.Emit(context).GetType("Startup")!.GetMethod("Create")!
                .CreateDelegate<Func<bool, Func<string[], Task<int>>>>();
            var first = create(true);
            var missing = Assert.Throws<PluginConfigurationException>(() => create(false));
            Assert.Contains("Launcher::IWorker", missing.Message);
            Assert.Equal(7, await first(["calc", "number", "--x", "7"]));
            Assert.Equal(8, await create(true)(["calc", "number", "--x", "8"]));
        }
        finally { context.Unload(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AliasedStartupBuildsUseEachReferencedFacadeAndItsExtension(bool sharedAlias)
    {
        const string friend = """[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Launcher")]""";
        var first = new GeneratorFixture([Local, friend], assemblyName: "CommandLibraryA");
        var second = new GeneratorFixture([Local.Replace("ctx.ExitCode = x;", "ctx.ExitCode = x + 100;"), friend], assemblyName: "CommandLibraryB");
        var startup = new GeneratorFixture(["""
            extern alias cmdlib;
            extern alias other;
            public interface IWorker { void Run(); }
            public static class Startup
            {
                public static async System.Threading.Tasks.Task<int[]> Run()
                {
                    string[] args = ["calc", "number", "--x", "7"];
                    var a = cmdlib::SuperCli.CliApplication.CreateBuilder();
                    var b = other::SuperCli.CliApplication.CreateBuilder();
                    Register(a);
                    Register(b);
                    await using var first = cmdlib::SuperCli.CliApplication.Build(a);
                    await using var second = other::SuperCli.CliApplication.Build(b);
                    await using var third = cmdlib::SuperCli.CliApplicationBuilderExtensions.Build(a);
                    await using var fourth = other::SuperCli.CliApplicationBuilderExtensions.Build(b);
                    return [await first.RunAsync(args), await second.RunAsync(args),
                        await third.RunAsync(args), await fourth.RunAsync(args)];
                }
                private static void Register(global::SuperCli.CliApplicationBuilder b) =>
                    global::SuperCli.ServiceRegistration.ImportService<IWorker>(b.Services);
            }
            """], assemblyName: "Launcher", dependencies: [
                first.Compilation.ToMetadataReference(aliases: sharedAlias ? ["shared", "cmdlib"] : ["cmdlib"]),
                new GeneratorFixture(["public class Auxiliary;"], assemblyName: "HiddenFacade").Compilation.ToMetadataReference(aliases: ["cmdlib"]),
                second.Compilation.ToMetadataReference(aliases: sharedAlias ? ["shared", "other"] : ["other"])]);
        var context = new AssemblyLoadContext("Aliased command libraries", isCollectible: true);
        try
        {
            first.Emit(context);
            second.Emit(context);
            var run = startup.Emit(context).GetType("Startup")!.GetMethod("Run")!.CreateDelegate<Func<Task<int[]>>>();
            var results = await run();
            Assert.Equal([7, 107, 7, 107], results);
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void EmptyStartupCanStillUseAnOlderLibraryFactoryWithoutTheBuildBridge()
    {
        var library = new GeneratorFixture(["""
            namespace SuperCli { public sealed class CliApplication { } }
            public static class LegacyFactory
            {
                public static SuperCli.CliApplication Create() => new();
            }
            """], assemblyName: "LegacyCommands");
        var startup = new GeneratorFixture(["""
            using SuperCli;
            public static class Startup
            {
                public static CliApplication Create() => LegacyFactory.Create();
            }
            """], dependencies: [library.Compilation.ToMetadataReference()]);
        startup.Emit();
        Assert.DoesNotContain(startup.Compilation.GetDiagnostics(), d => d.Id == "CS0436");
    }

    [Fact]
    public async Task ClosingAnApplicationWaitsForTheAdmittedCommandAndDisposesItsRootOnce()
    {
        var assembly = new GeneratorFixture(["""
            using System;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            using SuperCli.Attributes;
            public class Marker : IAsyncDisposable
            {
                public static int Disposals;
                public async ValueTask DisposeAsync() { await Task.Yield(); Disposals++; }
            }
            [Command("gate")] public class Gate(Marker marker)
            {
                public static TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
                public static TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                [Command("wait")] public async Task Wait()
                {
                    GC.KeepAlive(marker);
                    Started.SetResult();
                    await Release.Task;
                }
            }
            public static class Entry
            {
                public static async Task<bool> Check(string path)
                {
                    var builder = CliApplication.CreateBuilder().LoadPlugin(path);
                    builder.Services.AddSingleton<Marker>();
                    var app = builder.Build();
                    var run = app.RunAsync(["gate", "wait"]);
                    await Gate.Started.Task;
                    var close = app.DisposeAsync().AsTask();
                    bool pending = !close.IsCompleted && Marker.Disposals == 0;
                    Gate.Release.SetResult();
                    await run;
                    await close;
                    await app.DisposeAsync();
                    return pending && Marker.Disposals == 1;
                }
            }
            """]).Emit();
        var check = assembly.GetType("Entry")!.GetMethod("Check")!.CreateDelegate<Func<string, Task<bool>>>();
        Assert.True(await check(directory.FullName).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void BuildReportsSkippedAndRepeatedServiceDeclarations(int registrations)
    {
        var assembly = new GeneratorFixture(["""
            using SuperCli;
            public interface IClock { int Read(); }
            public static class Host
            {
                public static void Build(int registrations)
                {
                    var builder = CliApplication.CreateBuilder();
                    for (int i = 0; i < registrations; i++)
                        builder.Services.ExportTransient<IClock>(_ => throw new System.Exception());
                    builder.Build();
                }
            }
            """], assemblyName: "LocalHost").Emit();
        var build = assembly.GetType("Host")!.GetMethod("Build")!.CreateDelegate<Action<int>>();
        var error = Assert.Throws<PluginConfigurationException>(() => build(registrations));
        Assert.Contains("Provider 'LocalHost'", error.Message);
        Assert.Contains("LocalHost::IClock", error.Message);
        build(1);
    }

    [Fact]
    public async Task HostWithoutGlobalsCombinesRegisteredCommands()
    {
        WritePlugin("calc", "extra");
        var app = Plain.Value(directory.FullName);
        var help = await Run(app);
        Assert.Contains("calc extra", help.Output);
        Assert.Contains("calc number", help.Output);
        Assert.Equal((7, "", ""), await Run(app, "calc", "number", "--x", "7"));
    }

    [Fact]
    public async Task HelpVersionAndUnknownUseMergedMetadataBeforeRequiredGlobals()
    {
        WritePlugin("calc", "extra");
        var app = Required.Value(directory.FullName);
        foreach (var flag in new string?[] { null, "-h", "-?", "--help" })
        {
            string[] suffix = flag == null ? [] : [flag];
            var root = await Run(app, suffix);
            Assert.Equal(0, root.Code);
            Assert.Empty(root.Error);
            Assert.Contains("calc extra", root.Output);
            Assert.Contains("calc number", root.Output);
            var group = await Run(app, ["calc", .. suffix]);
            Assert.Equal(0, group.Code);
            Assert.Contains("插件帮助", group.Output);
            Assert.Contains("number", group.Output);
            if (flag != null)
            {
                var leaf = await Run(app, "calc", "extra", flag);
                Assert.Equal(0, leaf.Code);
                Assert.Contains("插件帮助", leaf.Output);
                Assert.Empty(leaf.Error);
                var local = await Run(app, "calc", "number", flag);
                Assert.Equal(0, local.Code);
                Assert.Contains("--x", local.Output);
                Assert.Empty(local.Error);
            }
        }
        Assert.Equal((0, "1.2.3", ""), await Run(app, "--version"));
        var unknown = await Run(app, "calc", "未知", "--help");
        Assert.Equal((1, (await Run(app, "calc")).Output, "Unknown command: 未知"), unknown);
        foreach (var leaf in new[] { "number", "extra" })
            Assert.Equal((1, "", "Required global option '--profile' was not provided."), await Run(app, "calc", leaf));
        var invalidLibrary = await Run(app, "calc", "-p", "dev", "extra");
        Assert.Equal(1, invalidLibrary.Code);
        Assert.Contains("Could not load native library", invalidLibrary.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachRunSharesScopedOptionsFormatterAndContextWithLocalFilters(bool plugins)
    {
        var app = Required.Value(plugins ? directory.FullName : null);
        Assert.Equal((7, "", ""), await Run(app, "calc", "number", "--x", "7", "-p", "dev"));
        Assert.Equal((0, "dev/3/markdown/called/3/True/False", ""),
            await Run(app, "scope", "-p", "dev", "show", "a b", "--output", "markdown", "--count", "3"));
        Assert.Equal((0, "生产//json/called/0/True/False", ""), await Run(app, "--profile", "生产", "scope", "show", ""));
        Assert.Equal((1, "", "Required global option '--profile' was not provided."), await Run(app, "scope", "show", "x"));
        Assert.Equal((23, "", ""), await Run(app, "-p", "dev", "scope", "quiet"));
        Assert.Equal((24, "", "业务错误"), await Run(app, "-p", "dev", "scope", "exit"));
    }

    [Fact]
    public async Task OverlappingLocalRunsKeepTheirOwnArgumentsTokenOptionsAndFormatter()
    {
        var assembly = new GeneratorFixture([Globals, Local, """
            using System;
            using System.Threading.Tasks;
            using SuperCli;
            using SuperCli.Attributes;
            namespace Sample;
            [Command("state")] public class State(Options options, IOutput output)
            {
                private static readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private static readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                private static string observed;

                [Command("wait")] public async Task Wait(CommandExecuteContext ctx)
                {
                    var token = ctx.CancellationToken;
                    var parsed = ctx.ParsedArgs;
                    Started.SetResult();
                    await Resume.Task;
                    observed = $"{ctx.CommandName}/{string.Join(",", ctx.Arguments)}/{options.Profile}/{output.Format}/" +
                               $"{token == ctx.CancellationToken}/{ReferenceEquals(parsed, ctx.ParsedArgs)}";
                }

                public static async Task<(int, int, string)> Check()
                {
                    await using var app = CliApplication.CreateBuilder().Build();
                    var pending = app.RunAsync(["state", "wait", "-p", "first", "--output", "markdown"]);
                    int other;
                    try
                    {
                        await Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        other = await app.RunAsync(["calc", "number", "--x", "7", "-p", "second"]);
                    }
                    finally { Resume.SetResult(); }
                    return (await pending, other, observed);
                }
            }
            """]).Emit();
        var check = assembly.GetType("Sample.State")!.GetMethod("Check")!.CreateDelegate<Func<Task<(int, int, string)>>>();
        Assert.Equal((0, 7, "state wait/state,wait/first/markdown/True/True"), await check());
    }

    [Theory]
    [InlineData("Unknown output format 'bogus'. Known formats: json, markdown.", "--output", "bogus", "--help")]
    [InlineData("Option '-p' requires a value.", "--help", "-p")]
    [InlineData("Failed to parse value '错误' for argument '--count'.", "--count", "错误", "--help")]
    [InlineData("Failed to parse value '3000000000' for argument '--count'.", "--count", "3000000000", "--help")]
    [InlineData("Option '--x' requires a value.", "-p", "dev", "calc", "number", "--x")]
    [InlineData("Option '--X' requires a value.", "-p", "dev", "calc", "number", "--X")]
    [InlineData("Failed to parse value '错误' for argument '--x'.", "-p", "dev", "calc", "number", "--x", "错误")]
    [InlineData("Failed to parse value '错误' for argument '--X'.", "-p", "dev", "calc", "number", "--X", "错误")]
    public async Task ExplicitInvalidOptionsReportEnglishBindingErrors(string expected, params string[] args)
    {
        var result = await Run(Required.Value(directory.FullName), args);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public async Task RepeatedOutputOptionsValidateEachPluginValueAndUseLastValidFormat()
    {
        string[] overwritten = ["--output", "bogus", "--output", "json", "--help"];
        Assert.Equal(0, (await Run(Plain.Value(null), overwritten)).Code);
        var app = Required.Value(directory.FullName);
        Assert.Equal((1, "", "Unknown output format 'bogus'. Known formats: json, markdown."), await Run(app, overwritten));
        var valid = await Run(app, "--output", "json", "-p", "dev", "scope", "show", "", "--output", "markdown");
        Assert.Equal(0, valid.Code);
        Assert.Empty(valid.Error);
        Assert.Contains("/markdown/", valid.Output);
    }

    [Theory]
    [InlineData("-p")]
    [InlineData("--profile")]
    [InlineData("--output")]
    public void BuildRejectsPluginPathConsumedByGlobalParser(string segment)
    {
        WritePlugin("calc", segment);
        var error = Assert.Throws<PluginConfigurationException>(() => Required.Value(directory.FullName));
        Assert.Contains($"calc {segment}", error.Message);
        Assert.Contains("Extra", error.Message);
    }

    [Theory]
    [InlineData("--hostname", "-h", "-h")]
    [InlineData("--hostname", "-?", "-?")]
    [InlineData("--help", "-x", "--help")]
    [InlineData("--version", "-x", "--version")]
    [InlineData("--hostname", "--output", "--output")]
    public async Task PluginBuildRejectsFrameworkSpellingOnHostGlobal(string name, string alias, string reserved)
    {
        var build = Compile(Entry, Local, $$"""
            using SuperCli.Attributes;
            namespace Sample;
            [GlobalOptions] public class Options
            {
                [Option("{{name}}", ShortName="{{alias}}")] public bool HostSetting { get; set; }
            }
            """);
        Assert.Equal((5, "", ""), await Run(build(null), "calc", "number", "--x", "5"));
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var error = Assert.Throws<PluginConfigurationException>(() => build(directory.FullName));
            Assert.Equal($"Framework option '{reserved}' conflicts with host global option '{name}' (Sample.Options.HostSetting).",
                error.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeafHelpAndOutputOptionsStopAtArgumentSeparator(bool plugins)
    {
        var app = Plain.Value(plugins ? directory.FullName : null);
        foreach (var flag in new[] { "--help", "-h", "-?", "--output" })
            Assert.Equal((7, "", ""), await Run(app, "calc", "number", "--x", "7", "--", flag, "bad"));

        var help = await Run(app, "calc", "number", "--help", "--", "--output", "bad");
        Assert.Equal(0, help.Code);
        Assert.Contains("Usage:", help.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiltersCanRewriteOrShortCircuitBeforeBindingWithoutChangingCallerArguments(bool plugins)
    {
        var app = Compile(Entry, """
            using System;
            using System.Threading.Tasks;
            using SuperCli;
            using SuperCli.Attributes;
            [Command("filter"), CommandFilter<Filter>]
            public class Commands
            {
                [Command("run")] public void Run(int x, CommandExecuteContext ctx) => ctx.ExitCode = x;
            }
            public class Filter : ICommandFilter
            {
                public Task HandleAsync(CommandExecuteContext ctx, Func<CommandExecuteContext, Task> next)
                {
                    if (ctx.Arguments[^1] == "skip") return Task.CompletedTask;
                    ctx.Arguments[3] = "9";
                    return next(ctx);
                }
            }
            """)(plugins ? directory.FullName : null);
        string[] args = ["filter", "run", "--x", "bad", "--", "--help"];
        Assert.Equal((9, "", ""), await Run(app, args));
        Assert.Equal("bad", args[3]);
        Assert.Equal((0, "", ""), await Run(app, "filter", "run", "--x", "bad", "--", "skip"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparatorCannotSupplyMissingOptionValuesOrHideEarlierErrors(bool plugins)
    {
        var app = Required.Value(plugins ? directory.FullName : null);
        Assert.Equal((1, "", "Required global option '--profile' was not provided."),
            await Run(app, "calc", "number", "--x", "7", "--", "-p", "ignored"));
        Assert.Equal((1, "", "Option '-p' requires a value."),
            await Run(app, "calc", "number", "--x", "7", "-p", "--", "--help"));
        Assert.Equal((1, "", "Option '--output' requires a value. Known formats: json, markdown."),
            await Run(app, "calc", "number", "--output", "--", "json"));
        Assert.Equal((1, "", "Option '--x' requires a value."),
            await Run(app, "-p", "dev", "calc", "number", "--x", "--", "--help"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandPathCanContainLiteralArgumentSeparator(bool plugins)
    {
        var app = Compile(Entry, Globals, """
            using System;
            using SuperCli;
            using SuperCli.Attributes;
            namespace Sample;
            [Command("r")] public class Commands(Options options)
            {
                [Command("--")] public void Echo([Argument] string value, CommandExecuteContext ctx) =>
                    Console.WriteLine($"[{value}]/{options.Profile}/{ctx.OutputFormat}/{string.Join("|", ctx.Arguments)}");
            }
            """)(plugins ? directory.FullName : null);
        Assert.Equal((0, "[two words]/dev/json/r|--|two words", ""),
            await Run(app, "r", "--", "two words", "-p", "dev"));
        // Output options are removed before global option values are read.
        Assert.Equal((0, "[test]/dev/json/r|--|test", ""),
            await Run(app, "r", "-p", "--output", "markdown", "dev", "--", "test", "--output", "json"));
        Assert.Equal((0, "[]/dev/markdown/r|--||--|--unknown|-p|other|--output|bad|-h", ""),
            await Run(app, "r", "-p", "dev", "--", "", "--output", "markdown", "--", "--unknown", "-p", "other", "--output", "bad", "-h"));
    }

    [Fact]
    public async Task PluginCommandMayUseLiteralSeparatorBeforeItsOptions()
    {
        WritePlugin("extra", "--", "run");
        var app = Required.Value(directory.FullName);
        var result = await Run(app, "extra", "-p", "dev", "--", "run", "--help", "--", "--count", "bad");
        Assert.Equal(0, result.Code);
        Assert.Contains("插件帮助", result.Output);
    }

    [Fact]
    public async Task StaticHostStillValidatesRequiredGlobalsBeforeHelp()
    {
        Assert.Equal((1, "", "Required global option '--profile' was not provided."), await Run(Required.Value(null), "--help"));
    }

    [Fact]
    public async Task RequiredNumericGlobalDistinguishesMissingFromExplicitZero()
    {
        var build = Compile(Entry, Local, """
            using SuperCli.Attributes;
            namespace Sample;
            [GlobalOptions] public class Options
            {
                [Option("--level")] public int Level { get; set; }
            }
            """);
        var app = build(directory.FullName);
        Assert.Equal(0, (await Run(app, "--help")).Code);
        Assert.Equal((1, "", "Required global option '--level' was not provided."), await Run(app, "calc", "number", "--x", "7"));
        Assert.Equal((7, "", ""), await Run(app, "--level", "0", "calc", "number", "--x", "7"));
        var legacy = build(null);
        Assert.Equal((7, "", ""), await Run(legacy, "calc", "number", "--x", "7"));
    }

    public void Dispose() => directory.Delete(true);
}

[Collection("Published plugins")]
public sealed class PackagedPluginHostTests(PublishedPluginFixture packages, NativeProbeFixture native) : IClassFixture<NativeProbeFixture>
{
    [Fact]
    public async Task NativeStartupForwardsStaticAndFriendBuildCallsUsingPackageDefaults()
    {
        var project = packages.CreateProject("AbiProbe");
        var lib = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "Library")).FullName;
        File.WriteAllText(Path.Combine(lib, "Library.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>
                <SuperCliInstallSkill>false</SuperCliInstallSkill>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="SuperCli" Version="$(SuperCliVersion)"/></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(lib, "Commands.cs"), """
            using SuperCli.Attributes;
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AbiProbe")]
            [Command("local")] public class Commands
            {
                [Command("run")] public void Run(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = 17;
            }
            """);
        var startup = Path.Combine(project, "AbiProbe.csproj");
        File.WriteAllText(startup, File.ReadAllText(startup).Replace("</Project>", """
              <ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup>
              <PropertyGroup>
                <PublishAot>true</PublishAot><IlcTreatWarningsAsErrors>true</IlcTreatWarningsAsErrors>
                <ILLinkTreatWarningsAsErrors>true</ILLinkTreatWarningsAsErrors>
                <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
              </PropertyGroup>
            </Project>
            """));
        File.WriteAllText(Path.Combine(project, "Program.cs"), """
            using SuperCli;
            using SuperCli.Exceptions;
            var builder = CliApplication.CreateBuilder();
            builder.Services.ImportService<IClock>();
            await using var first = CliApplication.Build(builder);
            await using var second = builder.Build();
            Console.WriteLine(await first.RunAsync(["local", "run"]));
            Console.WriteLine(await second.RunAsync(["local", "run"]));
            try { await using var skipped = CliApplication.Build(CliApplication.CreateBuilder()); }
            catch (PluginConfigurationException ex) { Console.WriteLine(ex.Message); return 0; }
            return 1;
            public interface IClock { long Read(); }
            """);
        var output = Path.Combine(project, "out");
        PublishedPluginFixture.DotNet(project, "publish", "-c", "Release", "-r", packages.Rid, "-o", output).EnsureSuccess();
        var executable = Path.Combine(output, OperatingSystem.IsWindows() ? "AbiProbe.exe" : "AbiProbe");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
            { RedirectStandardOutput = true, UseShellExecute = false })!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        var stdout = await stdoutTask;
        Assert.Equal(0, process.ExitCode);
        Assert.StartsWith("17\n17\nProvider 'AbiProbe'", stdout.ReplaceLineEndings("\n"));
        Assert.Contains("AbiProbe::IClock", stdout);
    }

    [Fact]
    public void PublicRunAsyncReturnsBeforeNativeCommandIsReleased()
    {
        var project = packages.CreateProject("AbiProbe");
        File.WriteAllText(Path.Combine(project, "Program.cs"), """
            using SuperCli;
            using SuperCli.Attributes;

            var app = CliApplication.CreateBuilder().LoadPlugin(args[0]).Build();
            var signal = args[1];
            // The caller must get the pending task before it can release the plugin.
            // Bound the subprocess even if RunAsync blocks before its first await.
            using var guard = new Timer(_ =>
            {
                Console.Error.WriteLine("Timed out waiting for the public RunAsync rendezvous.");
                Environment.Exit(90);
            }, null, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
            var pending = app.RunAsync(["calc", "wait", "--signal", signal]);
            while (!File.Exists(signal + ".ready")) await Task.Delay(10);
            if (pending.IsCompleted) return 91;
            Console.WriteLine($"local={await app.RunAsync(["control", "release", "--signal", signal])}");
            Console.WriteLine($"wait={await pending}");
            return await app.RunAsync(["calc", "average", "--x", "2", "--y", "4"]);

            [Command("control")] public class Control
            {
                [Command("release")] public void Release(string signal, SuperCli.CommandExecuteContext ctx)
                {
                    File.WriteAllText(signal + ".done", "");
                    ctx.ExitCode = 17;
                }
            }
            """);
        var output = Path.Combine(project, "out");
        PublishedPluginFixture.DotNet(project, "build", "-c", "Release", "-o", output).EnsureSuccess();
        var result = PublishedPluginFixture.DotNet(project, Path.Combine(output, "AbiProbe.dll"),
            native.Plugin.Value.Manifest, Path.Combine(project, "signal"));
        result.EnsureSuccess();
        Assert.Equal(["ready", "local=17", "wait=0", "3"],
            result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public void PackagedHostReportsProjectVersionAndExecutesIndependentNativeLeaf()
    {
        var project = packages.CreateProject("AbiProbe");
        File.WriteAllText(Path.Combine(project, "Program.cs"), """
            using SuperCli;
            var builder = CliApplication.CreateBuilder();
            builder.LoadPlugin(args[0]);
            return await builder.Build().RunAsync(args[1..]);
            """);
        File.WriteAllText(Path.Combine(project, "Options.cs"), PluginHostTests.Globals);
        var output = Path.Combine(project, "out");
        PublishedPluginFixture.DotNet(project, "build", "-c", "Release", "-p:Version=1.2.3", "-o", output).EnsureSuccess();
        var host = Path.Combine(output, "AbiProbe.dll");
        var plugin = native.Plugin.Value.Manifest;
        var version = PublishedPluginFixture.DotNet(project, host, plugin, "--version");
        version.EnsureSuccess();
        Assert.Equal("1.2.3", version.Stdout.Trim());
        var exit = PublishedPluginFixture.DotNet(project, host, plugin, "calc", "-p", "dev", "exit", "--code", "23");
        Assert.Equal(23, exit.ExitCode);
        Assert.Equal("Requested exit", exit.Stderr.Trim());
        foreach (var value in new[] { "", "two words" })
        {
            var invalid = PublishedPluginFixture.DotNet(project, host, plugin, "calc", "-p", "dev profile",
                "average", "--x", value, "--output", "markdown", "--y", "2");
            Assert.Equal(1, invalid.ExitCode);
            Assert.Equal($"Failed to parse value '{value}' for argument '--x'.", invalid.Stderr.Trim());
        }
    }
}
