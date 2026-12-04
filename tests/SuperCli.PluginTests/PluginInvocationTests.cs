using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SuperCli.Plugins;

namespace SuperCli.PluginTests;

[CollectionDefinition("Plugin console", DisableParallelization = true)]
public class PluginConsoleCollection;

[Collection("Plugin console")]
public class PluginInvocationTests
{
    private const string Source = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.Attributes;
        using SuperCli.Exceptions;

        namespace SuperCli
        {
            internal static partial class PluginServices
            {
                static partial void Configure(IServiceCollection services) => services.AddScoped<Sample.Local>();
            }
        }
        namespace Sample
        {
            public static unsafe class Bridge
            {
                public static int Invoke(byte[] request, int count, Func<int> cancelled, bool managed)
                {
                    var handle = GCHandle.Alloc(cancelled);
                    try
                    {
                        delegate* unmanaged[Cdecl]<byte*, int, delegate* unmanaged[Cdecl]<void*, int>, void*, int> execute = &PluginExports.Execute;
                        fixed (byte* bytes = request)
                        {
                            if (managed)
                                return SuperCli.Plugins.PluginInvocation.Execute(bytes, count, &IsCancelled,
                                    (void*)GCHandle.ToIntPtr(handle), PluginCatalog.Id, PluginCatalog.CatalogId,
                                    PluginServices.Create, PluginCatalog.ResolveCommand);
                            return execute(bytes, count, &IsCancelled, (void*)GCHandle.ToIntPtr(handle));
                        }
                    }
                    finally { handle.Free(); }
                }
                [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
                private static int IsCancelled(void* state) => ((Func<int>)GCHandle.FromIntPtr((nint)state).Target!)();
            }

            public class Local : IAsyncDisposable
            {
                public bool FailDisposal;
                public async ValueTask DisposeAsync()
                {
                    await Task.Yield();
                    if (FailDisposal) throw new InvalidOperationException("disposal failed");
                    Console.WriteLine("disposed");
                }
            }
            [Output] public record Result(string Value);
            public class BrokenExit() : CommandExitException(23)
            {
                public override string Message => throw new InvalidOperationException("诊断失败");
            }
            public class BrokenParse() : ArgumentParseException("error")
            {
                public override string Message => throw new InvalidOperationException("诊断失败");
            }
            public class Outer : ICommandFilter
            {
                public async Task HandleAsync(CommandExecuteContext c, Func<CommandExecuteContext,Task> next)
                {
                    Console.WriteLine($"outer {c.Items.Count}/{c.ExitCode}/{c.CancellationToken.IsCancellationRequested}");
                    c.Items["outer"] = true;
                    await next(c);
                    Console.WriteLine("outer done");
                }
            }
            public class Inner : ICommandFilter
            {
                public async Task HandleAsync(CommandExecuteContext c, Func<CommandExecuteContext,Task> next)
                {
                    Console.WriteLine("inner"); await next(c); Console.WriteLine("inner done");
                }
            }
            [Command("calc"), CommandFilter<Outer>]
            public class Commands(Local local, CommandExecuteContext context, IOutputFormatter formatter)
            {
                [Command("echo"), CommandFilter<Inner>]
                public async Task<int> Echo([Argument] string first, [Argument] string second, string tag)
                {
                    await Task.Yield();
                    Console.WriteLine($"{context.CommandName}/{context.CommandDepth}/{string.Join("|", context.Arguments)}");
                    Console.WriteLine(formatter.Serialize(new Result(first + "/" + second + "/" + tag)));
                    return 17;
                }
                [Command("exit")] public void Exit() => throw new CommandExitException(23,"停");
                [Command("fail")] public void Fail() => throw new ArgumentException("系统参数无效");
                [Command("number")] public void Number(int x) => Console.WriteLine("ran");
                [Command("wait")] public async Task Wait(CancellationToken token) => await Task.Delay(TimeSpan.FromSeconds(10), token);
                [Command("uncancelled")] public void Uncancelled() => throw new OperationCanceledException("business cancellation");
                [Command("bad-disposal")] public void BadDisposal() => local.FailDisposal = true;
                [Command("broken-exit")] public void BrokenExitMessage() => throw new BrokenExit();
                [Command("broken-parse")] public void BrokenParseMessage() => throw new BrokenParse();
                public static Action? WaitForPoll;
                [Command("finish")] public void Finish() => WaitForPoll!();
            }
        }
        """;

    private static readonly Lazy<Assembly> Fixture = new(() => new GeneratorFixture([Source], true).Emit());
    private static Assembly Plugin => Fixture.Value;
    private static string Fingerprint => (string)Plugin.GetType("SuperCli.PluginCatalog", true)!.GetField("CatalogId")!.GetRawConstantValue()!;

    private static byte[] Request(string command, string[]? args = null, string? id = null, string format = "json") =>
        JsonSerializer.SerializeToUtf8Bytes(new { catalogId = id ?? Fingerprint, path = new[] { "calc", command },
            args = args ?? ["calc", command], outputFormat = format });

    private static (int Code, string Output, string Error) Invoke(byte[] request, Func<int>? poll = null,
        int? count = null, bool managed = false)
    {
        var call = Plugin.GetType("Sample.Bridge", true)!.GetMethod("Invoke")!
            .CreateDelegate<Func<byte[], int, Func<int>, bool, int>>();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = call(request, count ?? request.Length, poll ?? (() => 0), managed);
            return (code, output.ToString().ReplaceLineEndings("\n"), error.ToString().TrimEnd());
        }
        finally { Console.SetOut(previousOut); Console.SetError(previousError); }
    }

    [Fact]
    public void ExportBelongsToPluginAndRunsItsScopedAsyncPipeline()
    {
        var attribute = Plugin.GetType("SuperCli.PluginExports", true)!.GetMethod("Execute")!
            .GetCustomAttribute<UnmanagedCallersOnlyAttribute>()!;
        Assert.Equal("supercli_execute_v1", attribute.EntryPoint);
        Assert.Equal([typeof(System.Runtime.CompilerServices.CallConvCdecl)], attribute.CallConvs);
        for (var i = 0; i < 2; i++)
        {
            var result = Invoke(Request("echo", ["calc","echo","a b","","--tag","甲","--tag","乙"], format: "markdown"));
            Assert.Equal("", result.Error);
            Assert.Equal(17, result.Code);
            Assert.Equal("outer 0/0/False\ninner\ncalc echo/2/calc|echo|a b||--tag|甲|--tag|乙\n## Result\n\n- **Value**: a b//乙\n\ninner done\nouter done\ndisposed\n", result.Output);
        }
    }

    [Fact]
    public void InvalidRequestsDoNotReachThePipeline()
    {
        var cases = new (byte[] Bytes, int? Count, string Message)[]
        {
            (Request("exit", id: "other"), null, "catalog"),
            (Request("exit", ["calc", "Exit"]), null, "path"),
            (Request("unknown"), null, "Unknown plugin command"),
            (Request("exit", format: "yaml"), null, "output"),
            ("{"u8.ToArray(), null, "JSON"), ("{}"u8.ToArray(), null, "request"),
            (Request("exit"), -1, "length"), ([], 1, "buffer"),
            (Encoding.UTF8.GetBytes("{\"path\":[null],\"args\":[null],\"outputFormat\":\"json\",\"catalogId\":\"a\"}"), null, "path")
        };
        foreach (var (bytes, count, message) in cases)
        {
            var result = Invoke(bytes, count: count);
            Assert.Equal(1, result.Code);
            Assert.Equal("", result.Output);
            Assert.Contains(message, result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("MathExtras", result.Error);
        }
    }

    [Fact]
    public void HostRequestWriterPreservesTheFourV1FieldsAndArgumentBoundaries()
    {
        var bytes = new PluginRequest("目录", ["calc","echo"], ["calc","echo","a b","","甲"], "markdown").ToUtf8();
        using var parsed = JsonDocument.Parse(bytes);
        var root = parsed.RootElement;
        Assert.Equal(4, root.EnumerateObject().Count());
        Assert.Equal("目录", root.GetProperty("catalogId").GetString());
        Assert.Equal(["calc","echo"], root.GetProperty("path").Deserialize<string[]>()!);
        Assert.Equal(["calc","echo","a b","","甲"], root.GetProperty("args").Deserialize<string[]>()!);
        Assert.Equal("markdown", root.GetProperty("outputFormat").GetString());
    }

    [Theory]
    [InlineData("exit", 23, "停")]
    [InlineData("fail", 1, "ArgumentException")]
    [InlineData("uncancelled", 1, "OperationCanceledException")]
    [InlineData("bad-disposal", 1, "InvalidOperationException")]
    public void ExceptionsStayWithinTheAbi(string command, int code, string message)
    {
        var result = Invoke(Request(command));
        Assert.Equal(code, result.Code);
        Assert.Contains(message, result.Error);
        if (code == 23) Assert.Equal(message, result.Error);
        else
        {
            Assert.Contains("MathExtras", result.Error);
            Assert.Contains($"calc {command}", result.Error);
            Assert.DoesNotContain("系统参数无效", result.Error);
        }
    }

    [Theory]
    [InlineData("broken-exit")]
    [InlineData("broken-parse")]
    public void BrokenExceptionMessageStaysInsideTheBoundary(string command)
    {
        var request = Request(command);
        // Probe the same managed boundary first so a regression fails this test before
        // calling into the unmanaged export, where an escaping exception is fatal.
        var probe = Invoke(request, managed: true);
        Assert.Equal(1, probe.Code);
        Assert.Contains("MathExtras", probe.Error);
        Assert.Contains($"calc {command}", probe.Error);
        Assert.DoesNotContain("诊断失败", probe.Error);
        Assert.Equal(probe, Invoke(request));
    }

    [Theory]
    [InlineData("--x", null, "Option '--x' requires a value.")]
    [InlineData("--X", null, "Option '--X' requires a value.")]
    [InlineData("--x", "bad", "Failed to parse value 'bad' for argument '--x'.")]
    [InlineData("--X", "错误", "Failed to parse value '错误' for argument '--X'.")]
    [InlineData("--x", "", "Failed to parse value '' for argument '--x'.")]
    [InlineData("--x", "--x", "Failed to parse value '--x' for argument '--x'.")]
    public void BindingReportsInvalidOrMissingOptionValues(string option, string? value, string expected)
    {
        string[] args = value == null ? ["calc", "number", option] : ["calc", "number", option, value];
        var result = Invoke(Request("number", args));
        Assert.Equal(1, result.Code);
        Assert.Equal(expected, result.Error);
        Assert.DoesNotContain("ran", result.Output);
    }

    [Fact]
    public void CancellationRaisedAfterInitialPollIsObservedWhenCommandThrows()
    {
        var field = Plugin.GetType("Sample.Commands", true)!.GetField("WaitForPoll")!;
        int checksBefore = 0, checksAfter = 0, requested = 0;
        field.SetValue(null, (Action)(() =>
        {
            Volatile.Write(ref requested, 1);
            throw new OperationCanceledException();
        }));
        try
        {
            var result = Invoke(Request("finish"), () =>
            {
                if (Volatile.Read(ref requested) == 1) { Interlocked.Increment(ref checksAfter); return 1; }
                Interlocked.Increment(ref checksBefore);
                return 0;
            });
            Assert.True(checksBefore >= 1);
            Assert.Equal(130, result.Code);
            Assert.True(checksAfter >= 1);
            Assert.Equal("", result.Error);
        }
        finally { field.SetValue(null, null); }
    }

    [Fact]
    public void CancellationBeforeAndDuringInvocationReturns130()
    {
        var before = Invoke(Request("exit"), () => -3);
        Assert.Equal((130, "", ""), before);
        int calls = 0;
        var during = Invoke(Request("wait"), () => Interlocked.Increment(ref calls) >= 2 ? 1 : 0);
        Assert.Equal(130, during.Code);
        Assert.Equal("", during.Error);
        Assert.Contains("disposed", during.Output);
        Assert.Equal(23, Invoke(Request("exit")).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmanagedReturnWaitsForActiveCallbackToFinish(bool cancelAtEnd)
    {
        using var polling = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        int calls = 0, active = 0, overlap = 0;
        var field = Plugin.GetType("Sample.Commands", true)!.GetField("WaitForPoll")!;
        field.SetValue(null, (Action)(() =>
        {
            if (!polling.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            finished.Set();
            if (cancelAtEnd) throw new OperationCanceledException();
        }));
        try
        {
            var task = Task.Run(() => Invoke(Request("finish"), () =>
            {
                if (Interlocked.Increment(ref active) > 1) Interlocked.Exchange(ref overlap, 1);
                try
                {
                    int call = Interlocked.Increment(ref calls);
                    if (call == 2) { polling.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
                    return call > 2 && cancelAtEnd ? 1 : 0;
                }
                finally { Interlocked.Decrement(ref active); }
            }));
            try
            {
                Assert.True(finished.Wait(TimeSpan.FromSeconds(8)));
                await Task.Delay(100);
                Assert.False(task.IsCompleted);
            }
            finally { release.Set(); await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            Assert.Equal(cancelAtEnd ? 130 : 0, (await task).Code);
            Assert.Equal(0, Volatile.Read(ref overlap));
            var afterReturn = Volatile.Read(ref calls);
            await Task.Delay(100);
            Assert.Equal(afterReturn, Volatile.Read(ref calls));
        }
        finally { field.SetValue(null, null); }
    }
}
