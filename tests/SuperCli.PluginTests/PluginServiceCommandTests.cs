using SuperCli.Plugins;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class PluginServiceCommandTests
{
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
            [Command("local")] public class Local(IBindingProbe probe) { [Command("run")] public int Run() => probe.Count; }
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
        var module = new PluginServiceBindingTests.Module("Faulty", plugin,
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
