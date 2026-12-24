using Microsoft.Extensions.DependencyInjection;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class LocalContextTests
{
    private delegate Task<(int Code, int Lookups)> RunHost(Action<CliApplicationBuilder> configure, string[] args);
    private static readonly Lazy<RunHost> Run = new(() => new GeneratorFixture(["""
        using System;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.Attributes;

        namespace SuperCli
        {
            // The generated code sees this local extension first. Count actual lookups
            // before DI returns its cached scoped instance, not just factory calls.
            internal static class ResolutionProbe
            {
                internal static int Lookups;
                public static T GetRequiredService<T>(this IServiceProvider services) where T : notnull
                {
                    if (typeof(T) == typeof(CommandExecuteContext)) Lookups++;
                    return ServiceProviderServiceExtensions.GetRequiredService<T>(services);
                }
            }
        }

        [Command("tree branch")]
        public class Commands
        {
            [Command("check")]
            public void Check(CommandExecuteContext ctx) =>
                ctx.ExitCode = ctx.Items.TryGetValue("id", out var id) ? (int)id : ctx.CommandDepth;
            [Command("format")]
            public Task Format(CommandExecuteContext ctx, IOutput output) =>
                output.WriteAsync(ctx.OutputFormat + "/" + output.Format).AsTask();
        }

        public static class Entry
        {
            public static async Task<(int, int)> Run(Action<CliApplicationBuilder> configure, string[] args)
            {
                var builder = CliApplication.CreateBuilder();
                configure(builder);
                await using var app = builder.Build();
                ResolutionProbe.Lookups = 0;
                return (await app.RunAsync(args), ResolutionProbe.Lookups);
            }
        }
        """]).Emit().GetType("Entry")!.GetMethod("Run")!.CreateDelegate<RunHost>());

    [Fact]
    public async Task NestedDispatchResolvesTheDefaultContextOnlyOnce()
    {
        Assert.Equal((3, 1), await Run.Value(_ => { }, ["tree", "branch", "check"]));
    }

    [Fact]
    public async Task LastUnkeyedScopedOverrideIsReused()
    {
        var ctx = new CommandExecuteContext { Items = { ["id"] = 42 } };
        var result = await Run.Value(builder =>
        {
            builder.Services.AddTransient<CommandExecuteContext>();
            builder.Services.AddScoped(_ => ctx);
            builder.Services.AddKeyedTransient<CommandExecuteContext>("other");
        }, ["tree", "branch", "check", "--output", "markdown"]);
        Assert.Equal((42, 1), result);
        Assert.Equal("markdown", ctx.OutputFormat);
        Assert.Equal("tree branch check", ctx.CommandName);
        Assert.Equal(42, ctx.ExitCode);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task TransientOverrideKeepsOriginalResolutionOrderAndIgnoresKeyedRegistrations(bool plugins, int count)
    {
        var directory = plugins ? Directory.CreateTempSubdirectory() : null;
        try
        {
            var calls = new List<CommandExecuteContext>();
            void Configure(CliApplicationBuilder builder)
            {
                builder.Services.AddTransient(_ =>
                {
                    var ctx = new CommandExecuteContext { Items = { ["id"] = calls.Count + 1 } };
                    calls.Add(ctx);
                    return ctx;
                });
                builder.Services.AddKeyedScoped<CommandExecuteContext>("other");
                if (directory != null) builder.LoadPlugin(directory.FullName);
            }

            Assert.Equal((count, count), await Run.Value(Configure, ["tree", "branch", "check", "--output", "markdown"]));
            Assert.Equal(count, calls.Count);
            Assert.Equal("markdown", calls[0].OutputFormat);
            Assert.Equal("markdown", calls[^1].OutputFormat);
            Assert.Equal("tree branch check", calls[^1].CommandName);
            calls.Clear();
            using var text = new StringWriter();
            var saved = Console.Out;
            try
            {
                Console.SetOut(text);
                Assert.Equal((0, count), await Run.Value(Configure, ["tree", "branch", "format", "--output", "markdown"]));
                Assert.Equal("markdown/markdown", text.ToString().Trim());
            }
            finally { Console.SetOut(saved); }
            calls.Clear();
            Assert.Equal((0, 1), await Run.Value(Configure, ["tree", "branch", "check", "--help"]));
            Assert.Single(calls);
        }
        finally { directory?.Delete(); }
    }
}
