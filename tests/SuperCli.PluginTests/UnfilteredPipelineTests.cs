using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class UnfilteredPipelineTests
{
    private static readonly Lazy<GeneratorFixture> Fixture = new(() => new GeneratorFixture(["""
        using System;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.Attributes;

        [Command("job")]
        public class Job(CommandExecuteContext ctx, Action<string, CommandExecuteContext> observe) : IDisposable
        {
            [Command("run")]
            public async Task Run(int value)
            {
                await Task.Yield();
                observe("call", ctx);
                ctx.ExitCode = value;
            }

            [Command("empty")]
            public async Task Empty()
            {
                await Task.Yield();
                ctx.ExitCode = 19;
                observe("call", ctx);
            }

            public void Dispose() => observe("dispose", ctx);

            public static async Task<int> Invoke(string[] args, Action<string, CommandExecuteContext> observe)
            {
                var builder = CliApplication.CreateBuilder();
                builder.Services.AddScoped(sp =>
                {
                    var context = sp.GetRequiredService<CommandExecuteContext>();
                    observe("activate", context);
                    return new Job(context, observe);
                });
                await using var app = builder.Build();
                return await app.RunAsync(args);
            }
        }
        """]));

    private delegate Task<int> InvokeHost(string[] args, Action<string, CommandExecuteContext> observe);
    private static readonly Lazy<InvokeHost> Invoke = new(() =>
        Fixture.Value.Emit().GetType("Job")!.GetMethod("Invoke")!.CreateDelegate<InvokeHost>());

    [Fact]
    public void UnfilteredPipelinesDoNotConstructParserFiltersOrCaptureDelegates()
    {
        var tree = Fixture.Value.Compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("CommandFiltersPipelines.g.cs"));
        var nodes = tree.GetRoot().DescendantNodes();
        Assert.DoesNotContain(nodes, node => node is AnonymousFunctionExpressionSyntax);
        Assert.DoesNotContain(nodes.OfType<ObjectCreationExpressionSyntax>(),
            creation => creation.Type.ToString().Contains("ParseArgsFilter__"));
    }

    [Theory]
    [InlineData(17, "job", "run", "--value", "17")]
    [InlineData(19, "job", "empty")]
    public async Task AsyncCommandsExposeParsedArgsAndFinalExitCodeToScopedServices(int expected, params string[] args)
    {
        var events = new List<(string Stage, object? Parsed, int Code)>();
        var code = await Invoke.Value(args, (stage, ctx) => events.Add((stage, ctx.ParsedArgs, ctx.ExitCode)));
        Assert.Equal(expected, code);
        Assert.Equal(["activate", "call", "dispose"], events.Select(e => e.Stage));
        Assert.Null(events[0].Parsed);
        Assert.NotNull(events[1].Parsed);
        Assert.Same(events[1].Parsed, events[2].Parsed);
        Assert.Equal(expected, events[2].Code);
    }

    [Fact]
    public async Task InvalidInputStillActivatesAndDisposesTheCommandWithoutInvokingIt()
    {
        var events = new List<string>();
        var code = await Invoke.Value(["job", "run", "--value", "bad"], (stage, ctx) =>
        {
            events.Add(stage);
            Assert.Null(ctx.ParsedArgs);
        });
        Assert.Equal(1, code);
        Assert.Equal(["activate", "dispose"], events);
    }
}
