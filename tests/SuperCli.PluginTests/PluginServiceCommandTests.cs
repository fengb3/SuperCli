using SuperCli.Plugins;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class PluginServiceCommandTests
{
    private static readonly Lazy<Func<string[], Task<int>>> RunHost = new(() =>
    {
        const string host = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            using SuperCli.Attributes;
            public interface IReport { int Read(); }
            [Command("report")] public sealed class Report(IReport report)
            {
                [Command("read")] public void Read(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = report.Read();
            }
            [Command("local")] public sealed class Local
            {
                [Command("fail")] public void Fail() => throw new InvalidOperationException("command failed");
                [Command("filtered"), CommandFilter<ReportFilter>] public void Filtered() { }
            }
            public sealed class ReportFilter(IReport report) : ICommandFilter
            {
                public Task HandleAsync(CommandExecuteContext ctx, Func<CommandExecuteContext, Task> next)
                {
                    report.Read();
                    return next(ctx);
                }
            }
            public static class Program
            {
                public static async Task<int> Run(string[] args)
                {
                    var builder = CliApplication.CreateBuilder();
                    builder.Services.ImportService<IReport>();
                    await using var app = builder.Build();
                    return await app.RunAsync(args);
                }
            }
            """;
        return new GeneratorFixture([host]).Emit().GetType("Program")!.GetMethod("Run")!
            .CreateDelegate<Func<string[], Task<int>>>();
    });

    [Theory]
    [InlineData("report", "read")]
    [InlineData("local", "filtered")]
    public async Task HostReportsMissingRequiredImport(string group, string command)
    {
        using var error = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(error);
            Assert.Equal(1, await RunHost.Value([group, command]));
        }
        finally { Console.SetError(previous); }
        Assert.Contains("IReport", error.ToString());
    }

    [Fact]
    public async Task HostCommandBusinessExceptionStillPropagates()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunHost.Value(["local", "fail"]));
        Assert.Equal("command failed", ex.Message);
    }

    [Theory]
    [InlineData("local", "Faulty", "IBindingProbe", "Bind", "read refused")]
    [InlineData("reverse", "CommandHost", "ICallback", "Echo", "echo refused")]
    public async Task CommandReportsServiceFault(string route, params string[] details)
    {
        const string host = """
            using System;
            using System.Threading.Tasks;
            using SuperCli;
            using SuperCli.Attributes;
            using SuperCli.Plugins;
            using SuperCli.PluginTests;
            using Microsoft.Extensions.DependencyInjection;
            public static class HostSetup
            {
                public static void Configure(IServiceCollection services)
                {
                    services.AddScoped<CommandExecuteContext>();
                    services.AddScoped<Local>();
                    services.ImportService<IBindingProbe>();
                    services.ExportScoped<ICallback>(_ => new Callback());
                }
                public static Task<int> Run(PluginApplicationSession session, string[] args) => new CliApplication(session).RunAsync(args);
                public static HostCommandCatalog Catalog() => GeneratedCommandCatalog.CreateHostCatalog();
            }
            public class Callback : ICallback
            {
                public string Echo(string input) => throw new InvalidOperationException("echo refused");
                public int Inspect(CountedValue value) => 0;
            }
            [Command("local")] public class Local(IBindingProbe probe)
            {
                [Command("run")] public void Run(SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = probe.Count;
            }
            """;
        const string plugin = """
            using System;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli.Attributes;
            using SuperCli.PluginTests;
            namespace SuperCli;
            internal static partial class PluginServices
            {
                static partial void Configure(IServiceCollection s)
                {
                    s.ImportService<ICallback>();
                    s.ExportScoped<IBindingProbe>(_ => throw new InvalidOperationException("read refused"));
                }
            }
            [Command("reverse")] public class Reverse(ICallback callback)
            {
                [Command("run")] public void Run() => callback.Echo("x");
            }
            """;
        await AssertCommandError(host, plugin, route, details);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("reverse")]
    public async Task CommandReportsContractFingerprintMismatch(string route)
    {
        const string host = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli;
            using SuperCli.Attributes;
            using SuperCli.Plugins;
            public interface IChanged { int Read(); }
            public static class HostSetup
            {
                public static void Configure(IServiceCollection s)
                {
                    s.AddScoped<CommandExecuteContext>();
                    s.AddScoped<Local>();
                    s.ImportService<IChanged>();
                    s.ExportScoped<IChanged>(_ => throw new Exception("unreachable"));
                }
                public static Task<int> Run(PluginApplicationSession session, string[] args) => new CliApplication(session).RunAsync(args);
                public static HostCommandCatalog Catalog() => GeneratedCommandCatalog.CreateHostCatalog();
            }
            [Command("local")] public class Local(IChanged service) { [Command("run")] public void Run() => service.Read(); }
            """;
        const string plugin = """
            using System;
            using Microsoft.Extensions.DependencyInjection;
            using SuperCli.Attributes;
            public interface IChanged { string Read(); }
            namespace SuperCli
            {
                internal static partial class PluginServices
                {
                    static partial void Configure(IServiceCollection s)
                    {
                        s.ImportService<IChanged>();
                        s.ExportScoped<IChanged>(_ => throw new Exception("unreachable"));
                    }
                }
                [Command("reverse")] public class Reverse(IChanged service) { [Command("run")] public void Run() => service.Read(); }
            }
            """;
        await AssertCommandError(host, plugin, route, ["CommandHost::IChanged", "mismatched fingerprint"], "CommandHost");
    }

    private static async Task AssertCommandError(string host, string plugin, string route, string[] details,
        string? pluginAssemblyName = null)
    {
        var module = new PluginServiceBindingTests.Module("Faulty", plugin, assemblyName: pluginAssemblyName,
            commands: [new(["reverse", "run"], "", "", [])], independentRuntime: true);
        var assembly = new GeneratorFixture([host], assemblyName: "CommandHost").Emit();
        var setup = assembly.GetType("HostSetup")!;
        var catalog = setup.GetMethod("Catalog")!.CreateDelegate<Func<HostCommandCatalog>>()();
        var run = setup.GetMethod("Run")!.CreateDelegate<Func<PluginApplicationSession, string[], Task<int>>>();
        await using var app = PluginServiceBindingTests.Build(catalog, assembly, module);
        using var error = new StringWriter();
        var previous = Console.Error;
        try
        {
            Console.SetError(error);
            Assert.Equal(1, await run(app, [route, "run"]));
        }
        finally { Console.SetError(previous); }
        foreach (var detail in details) Assert.Contains(detail, error.ToString());
        Assert.DoesNotContain("Unexpected", error.ToString());
    }
}
