using System.Globalization;
using SuperCli;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace MathExtras;

/// <summary>Extra arithmetic commands</summary>
[Command("calc")]
internal partial class MathCommands(IOutputFormatter formatter)
{
    /// <summary>计算平均值</summary>
    /// <param name="x">First value</param>
    /// <param name="y">Second value</param>
    /// <example>calc average --x 2 --y 4</example>
    [Command("average")]
    public void Average(double x, double y) =>
        Console.WriteLine(((x + y) / 2).ToString(CultureInfo.InvariantCulture));

    [Command("wait")]
    public async Task Wait(CancellationToken token, string? signal = null)
    {
        Console.WriteLine("ready");
        if (signal == null)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Console.WriteLine("cancelled");
                throw;
            }
            return;
        }
        File.WriteAllText(signal + ".ready", "");
        while (!File.Exists(signal + ".done"))
            await Task.Delay(10, token);
    }

    [Command("exit")]
    public void Exit(int code) => throw new CommandExitException(code, "Requested exit");

    [Command("echo"), CommandFilter<EchoFilter>]
    public async Task Echo([Argument] string text)
    {
        await Task.Yield();
        Console.WriteLine($"[{text}]");
    }

    [Command("report")]
    public void Report(int value) => Console.WriteLine(formatter.Serialize(new MathReport { Value = value }));
}

[Output]
public class MathReport
{
    public int Value { get; set; }
}

public class EchoFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        Console.WriteLine("before");
        await next(context);
        Console.WriteLine("after");
    }
}
