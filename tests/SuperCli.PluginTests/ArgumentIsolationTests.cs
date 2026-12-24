namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class ArgumentIsolationTests
{
    private delegate (IAsyncDisposable App, Func<string[], Task<int>> Run) Build(
        string? path, Action<CommandExecuteContext, string?> rewrite);

    private static readonly Lazy<Build> Plain = new(() => Compile(false));
    private static readonly Lazy<Build> WithGlobals = new(() => Compile(true));

    private static Build Compile(bool globals) => new GeneratorFixture([$$"""
        #nullable enable
        using System;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.Attributes;

        {{(globals ? "[GlobalOptions]" : "")}}
        public class Options
        {
            [Option("--profile", ShortName = "-p")] public string Profile { get; set; } = "default";
        }

        public class Rewrite(IServiceProvider services, Action<CommandExecuteContext, string?> rewrite) : ICommandFilter
        {
            public Task HandleAsync(CommandExecuteContext ctx, Func<CommandExecuteContext, Task> next)
            {
                rewrite(ctx, services.GetService<Options>()?.Profile);
                return next(ctx);
            }
        }

        [Command("calc"), CommandFilter<Rewrite>]
        public class Commands
        {
            [Command("run")] public void Run(int x, SuperCli.CommandExecuteContext ctx) => ctx.ExitCode = x;

            public static (IAsyncDisposable, Func<string[], Task<int>>) Build(
                string? path, Action<CommandExecuteContext, string?> rewrite)
            {
                var builder = CliApplication.CreateBuilder();
                builder.Services.AddSingleton(rewrite);
                if (path != null) builder.LoadPlugin(path);
                var app = builder.Build();
                return (app, app.RunAsync);
            }
        }
        """]).Emit().GetType("Commands")!.GetMethod("Build")!.CreateDelegate<Build>();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReusingCallerArrayGivesEachFilterItsOwnMutableArguments(bool plugins, bool globals)
    {
        var directory = plugins ? Directory.CreateTempSubdirectory() : null;
        try
        {
            var seen = new List<string[]>();
            var host = (globals ? WithGlobals : Plain).Value(directory?.FullName, (ctx, profile) =>
            {
                seen.Add(ctx.Arguments);
                Assert.Equal("original", ctx.Arguments[3]);
                ctx.Arguments[3] = seen.Count == 1 ? "11" : "22";
                Assert.Equal(globals ? "default" : null, profile);
                Assert.Equal("json", ctx.OutputFormat);
            });
            await using var app = host.App;
            string[] args = ["calc", "run", "--x", "original"];
            Assert.Equal(11, await host.Run(args));
            Assert.Equal(22, await host.Run(args));
            Assert.NotSame(args, seen[0]);
            Assert.NotSame(seen[0], seen[1]);
            Assert.Equal("11", seen[0][3]);
            Assert.Equal("original", args[3]);
        }
        finally { directory?.Delete(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrippingRepeatedGlobalsPreservesArgumentOrderAndLiteralTail(bool plugins)
    {
        var directory = plugins ? Directory.CreateTempSubdirectory() : null;
        try
        {
            string[] prefix = ["calc", "-p", "old", "run", "--x", "original", "--profile", "last"];
            string[] tail = ["--", "--profile", "literal", "--output", "invalid"];
            string[] special = [.. prefix, "--output", "markdown", .. tail];
            var hasTail = false;
            var host = WithGlobals.Value(directory?.FullName, (ctx, profile) =>
            {
                Assert.Equal("last", profile);
                Assert.Equal(hasTail ? "markdown" : "json", ctx.OutputFormat);
                string[] expected = ["calc", "run", "--x", "original", .. (hasTail ? tail : Array.Empty<string>())];
                Assert.Equal(expected, ctx.Arguments);
                ctx.Arguments[3] = "17";
                if (hasTail) ctx.Arguments[^1] = "changed";
            });
            await using var app = host.App;
            foreach (var args in new[] { prefix, special })
            {
                var original = args.ToArray();
                Assert.Equal(17, await host.Run(args));
                Assert.Equal(original, args);
                hasTail = true;
            }

            // Stripping --output leaves a dangling global option just before the separator.
            var stderr = Console.Error;
            using var error = new StringWriter();
            try
            {
                Console.SetError(error);
                Assert.Equal(1, await host.Run(["calc", "run", "-p", "--output", "markdown", "--", "--help"]));
                Assert.Equal("Option '-p' requires a value.", error.ToString().Trim());
            }
            finally { Console.SetError(stderr); }
        }
        finally { directory?.Delete(); }
    }
}
