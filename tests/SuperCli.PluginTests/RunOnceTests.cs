namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class RunOnceTests
{
    private const string Commands = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using SuperCli;
        using SuperCli.Attributes;
        using SuperCli.Exceptions;

        public static class Entry
        {
            public static async Task<int> Run(bool once, string[] args)
            {
                if (once) return await CliApplication.RunOnceAsync(args);
                await using var app = CliApplication.CreateBuilder().Build();
                return await app.RunAsync(args);
            }
        }

        [Command("probe")] public class Probe
        {
            [Command("run")] public void Run(string str, int num, bool flag = false) =>
                Console.Write($"{str}/{num}/{flag}");

            [Command("echo")] public void Echo([Argument] string text, int? count = null) =>
                Console.Write($"{text}/{count}");

            [Command("exit")] public void Exit()
            {
                Console.Write("called");
                throw new CommandExitException(23, "stop");
            }

            private static int calls;
            [Command("fault")] public void Fault() =>
                throw new InvalidOperationException($"call {++calls}");

            [Command("async")] public async Task Wait(CommandExecuteContext ctx)
            {
                await Task.Yield();
                ctx.ExitCode = 12;
            }
            [Command("filtered"), CommandFilter<Stop>] public int Filtered() => 11;
            [Command("context")] public void Context(CommandExecuteContext ctx, CancellationToken token,
                IOutput output) => Console.Write($"{ctx.CommandName}/{token.CanBeCanceled}/{output.Format}");
        }

        public class Stop : ICommandFilter
        {
            public Task HandleAsync(CommandExecuteContext ctx, Func<CommandExecuteContext, Task> next)
            {
                ctx.ExitCode = 19;
                return Task.CompletedTask;
            }
        }

        [Command("resource")] public class Resource : IAsyncDisposable
        {
            [Command("run")] public void Run() => Console.Write("run");
            public async ValueTask DisposeAsync() { await Task.Yield(); Console.Write("/disposed"); }
        }

        [Command("service")] public class Service(IServiceProvider provider)
        {
            [Command("run")] public void Run(CommandExecuteContext ctx) =>
                ctx.ExitCode = ReferenceEquals(provider.GetService(typeof(CommandExecuteContext)), ctx) ? 42 : 1;
        }
        """;

    private static readonly Lazy<Func<bool, string[], Task<int>>> Host = new(() => Compile([Commands]));

    private static Func<bool, string[], Task<int>> Compile(string[] sources, bool allowUnsafe = false) =>
        new GeneratorFixture(sources, allowUnsafe: allowUnsafe).Emit().GetType("Entry")!.GetMethod("Run")!
            .CreateDelegate<Func<bool, string[], Task<int>>>();

    private static async Task<(int Code, string Output, string Error)> Capture(
        Func<bool, string[], Task<int>> run, bool once, params string[] args)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            return (await run(once, args), output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    [Theory]
    [InlineData("probe", "run", "--str", "hello world", "--num", "13", "--flag")]
    [InlineData("probe", "run", "--NUM", "-2", "--Str", "")]
    [InlineData("probe", "run", "--str", "old", "--num", "2", "--str", "new", "--num", "3")]
    [InlineData("probe", "run", "--str", "x", "--num", "1", "--", "--help", "--output", "bad")]
    [InlineData("probe", "run", "--str", "--help", "--num", "1")]
    [InlineData("probe", "run", "--str", "x", "--num", "bad", "--help")]
    [InlineData("probe", "run", "--str", "x", "--num", "2147483648")]
    [InlineData("probe", "run", "--str", "x", "--num")]
    [InlineData("probe", "run", "--num", "3")]
    [InlineData("probe", "run", "--str", "x", "--num", "1", "--bad")]
    [InlineData("probe", "run", "--output", "bad", "--help")]
    [InlineData("probe", "echo", "two words")]
    [InlineData("probe", "echo", "--count", "4", "--text", "x")]
    [InlineData("probe", "unknown")]
    [InlineData("--version")]
    public async Task MatchesFullHostForBindingHelpAndErrors(params string[] args)
    {
        var original = args.ToArray();
        var expected = await Capture(Host.Value, false, args);
        Assert.Equal(expected, await Capture(Host.Value, true, args));
        Assert.Equal(original, args);
    }

    [Theory]
    [InlineData("probe", "async", 12, "")]
    [InlineData("probe", "filtered", 19, "")]
    [InlineData("probe", "context", 0, "probe context/True/json")]
    [InlineData("resource", "run", 0, "run/disposed")]
    [InlineData("service", "run", 42, "")]
    public async Task PreservesHostServicesFiltersAndAsyncCleanup(string group, string command, int code, string output)
    {
        Assert.Equal((code, output, ""), await Capture(Host.Value, true, group, command));
    }

    [Fact]
    public async Task RequiredGlobalsStillApplyToSimpleCommands()
    {
        var run = Compile([Commands, PluginHostTests.Globals]);
        string[] args = ["probe", "run", "--str", "x", "--num", "1"];
        var expected = await Capture(run, false, args);
        Assert.Equal(1, expected.Code);
        Assert.Equal(expected, await Capture(run, true, args));
        Assert.Equal((0, "x/1/False", ""), await Capture(run, true, ["-p", "dev", .. args]));
    }

    [Fact]
    public async Task OnlyPlainCommandsBypassTheHostAndNeverLeakAmbientState()
    {
        var assembly = new GeneratorFixture(["""
            using System;
            using SuperCli.Attributes;
            [Command("plain")] public class Plain
            {
                public static Action<int> Observe;
                [Command("run")] public void Run(int x) => Observe(x);
                [Command("ping")] public void Ping() => Observe(0);
            }
            [Command("custom")] public class Custom
            {
                public Custom() { }
                [Command("run")] public void Run() => Plain.Observe(0);
            }
            [Command("event")] public class WithEvent
            {
                public event Action<int> Read = Plain.Observe;
                [Command("run")] public void Run() => Read(0);
            }
            """], allowUnsafe: false).Emit();
        var ambient = new AsyncLocal<int>();
        var observations = new List<int>();
        assembly.GetType("Plain")!.GetField("Observe")!.SetValue(null, (Action<int>)(value =>
        {
            ambient.Value++;
            observations.Add((Plugins.PluginCallChain.Current == null ? 10 : 20) + value);
        }));
        var once = assembly.GetType("SuperCli.CliApplication")!.GetMethod("RunOnceAsync")!
            .CreateDelegate<Func<string[], ValueTask<int>>>();
        Assert.Equal(0, await once(["plain", "run", "--x", "3"]));
        Assert.Equal(0, ambient.Value);
        Assert.Equal(0, await once(["plain", "ping"]));
        Assert.Equal(0, await once(["plain", "ping", "--unexpected"]));
        Assert.Equal(0, await once(["plain", "run", "--x", "3", "--output", "json"]));
        Assert.Equal(0, await once(["custom", "run"]));
        Assert.Equal(0, await once(["event", "run"]));
        Assert.Equal([13, 10, 20, 23, 20, 20], observations);
    }

    [Fact]
    public async Task RoutesWideCommandTreesAndRespectsTheCurrentNumberFormat()
    {
        var methods = string.Join("\n", Enumerable.Range(0, 128).Select(i =>
            $"[Command(\"item-{i}\")] public void Item{i}(int n) => System.Console.Write({i} + n);"));
        var run = Compile([Commands, $$"""
            using SuperCli.Attributes;
            [Command("wide")] public class Wide { {{methods}} }
            """]);
        var original = System.Globalization.CultureInfo.CurrentCulture;
        var custom = (System.Globalization.CultureInfo)original.Clone();
        custom.NumberFormat.NegativeSign = "~";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = custom;
            foreach (var index in new[] { 0, 64, 127 })
            {
                string[] args = ["wide", $"item-{index}", "--n", "~2"];
                var expected = (0, (index - 2).ToString(custom), "");
                Assert.Equal(expected, await Capture(run, true, args));
                Assert.Equal(expected, await Capture(run, false, args));
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public async Task RunOnceStillChecksCompiledServiceDeclarations()
    {
        var run = Compile([Commands, """
            using SuperCli;
            public interface IClock { int Read(); }
            public static class Setup
            {
                public static void Configure(CliApplicationBuilder builder) => builder.Services.ImportService<IClock>();
            }
            """], allowUnsafe: true); // Native service proxies require unsafe code.
        await Assert.ThrowsAsync<Exceptions.PluginConfigurationException>(() =>
            run(true, ["probe", "run", "--str", "x", "--num", "1"]));
    }

    [Fact]
    public async Task ExceptionsDoNotRetryTheCommand()
    {
        Assert.Equal((23, "called", "stop" + Environment.NewLine), await Capture(Host.Value, true, "probe", "exit"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Host.Value(true, ["probe", "fault"]));
        Assert.Equal("call 1", error.Message);
    }
}
