namespace SuperCli.PluginTests;

[Collection("Plugin console")]
public sealed class OutputLifetimeTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Threading;
        using System.Threading.Tasks;
        using SuperCli;
        using SuperCli.Attributes;

        public static class Entry
        {
            public static readonly TaskCompletionSource<int> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public static readonly TaskCompletionSource<int> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public static readonly CancellationTokenSource Cancel = new();
            public static readonly List<string> Events = new();
            public static async Task<int> Run()
            {
                await using var app = CliApplication.CreateBuilder().Build();
                int first = await app.RunAsync(new[] { "items", "get", "--output", "wait" });
                int second = await app.RunAsync(new[] { "items", "count" });
                return second == 0 ? first : -1;
            }
        }

        public sealed class TokenFilter : ICommandFilter
        {
            public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
            {
                context.CancellationToken = Entry.Cancel.Token;
                try { await next(context); }
                catch (OperationCanceledException ex) when (ex.CancellationToken == context.CancellationToken)
                {
                    Entry.Events.Add("cancel");
                    context.ExitCode = 130;
                }
            }
        }

        [Command("items")]
        public class Commands : IAsyncDisposable
        {
            [Command("count")] public int Count() => 17;

            [Command("get"), CommandFilter<TokenFilter>]
            public async IAsyncEnumerable<int> Get([EnumeratorCancellation] CancellationToken token = default)
            {
                if (token != Entry.Cancel.Token) throw new Exception("wrong enumerator token");
                try
                {
                    Entry.Events.Add("first");
                    yield return 1;
                    Entry.Events.Add("second");
                    yield return 2;
                }
                finally
                {
                    await Task.Yield();
                    Entry.Events.Add("iterator disposed");
                }
            }

            public async ValueTask DisposeAsync()
            {
                await Task.Yield();
                Entry.Events.Add("command disposed");
            }
        }

        [OutputFormat("wait")]
        public sealed class SlowWriter : OutputFormatterBase, IAsyncDisposable
        {
            public override void WriteString(string name, string value) => Entry.Events.Add("write " + value);

            public override async ValueTask FlushAsync(CancellationToken token)
            {
                Entry.Events.Add("flush");
                Entry.First.TrySetResult(0);
                await Entry.Resume.Task.WaitAsync(token);
            }

            public override ValueTask EndOutputAsync(CancellationToken token)
            {
                Entry.Events.Add("end");
                return default;
            }

            public async ValueTask DisposeAsync()
            {
                await Task.Yield();
                Entry.Events.Add("formatter disposed");
            }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitsForEachFlushAndDisposesInsideInvocationBeforeReset(bool cancel)
    {
        var entry = new GeneratorFixture([Source]).Emit().GetType("Entry")!;
        T Field<T>(string name) => (T)entry.GetField(name)!.GetValue(null)!;
        var first = Field<TaskCompletionSource<int>>("First");
        var resume = Field<TaskCompletionSource<int>>("Resume");
        using var source = Field<CancellationTokenSource>("Cancel");
        var events = Field<List<string>>("Events");
        var run = entry.GetMethod("Run")!.CreateDelegate<Func<Task<int>>>();
        var stdout = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            var invocation = run();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["first", "write 1", "flush"], events);
            Assert.False(invocation.IsCompleted);
            if (cancel) await source.CancelAsync();
            else resume.SetResult(0);
            Assert.Equal(cancel ? 130 : 0, await invocation.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("17", output.ToString().Trim());
            string[] expected = cancel
                ? ["first", "write 1", "flush", "iterator disposed", "cancel"]
                : ["first", "write 1", "flush", "second", "write 2", "flush", "iterator disposed", "end"];
            Assert.Equal([.. expected, "formatter disposed", "command disposed", "command disposed"], events);
        }
        finally
        {
            resume.TrySetResult(0);
            Console.SetOut(stdout);
        }
    }
}
