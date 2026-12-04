using System.Globalization;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace MathExtras;

/// <summary>Extra arithmetic commands</summary>
[Command("calc")]
internal partial class MathCommands
{
    /// <summary>计算平均值</summary>
    /// <param name="x">First value</param>
    /// <param name="y">Second value</param>
    /// <example>calc average --x 2 --y 4</example>
    [Command("average")]
    public void Average(double x, double y) =>
        Console.WriteLine(((x + y) / 2).ToString(CultureInfo.InvariantCulture));

    [Command("wait")]
    public async Task Wait(CancellationToken token)
    {
        Console.WriteLine("ready");
        await Task.Delay(Timeout.Infinite, token);
    }

    [Command("exit")]
    public void Exit(int code) => throw new CommandExitException(code, "Requested exit");
}
