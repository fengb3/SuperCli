using SuperCli.Attributes;
using Reports;

namespace FixtureHost;

/// <summary>Arithmetic commands</summary>
[Command("calc")]
internal partial class HostCommands
{
    /// <summary>Add two integers</summary>
    [Command("add")]
    public void Add(int x, int y) => Console.WriteLine(x + y);
}

[Command("client")]
internal partial class ClientCommands(IReport report)
{
    [Command("write")]
    public void Write() => Console.WriteLine(report.Write("test"));

    [Command("wait")]
    public async Task Wait(CancellationToken token)
    {
        Console.WriteLine("ready");
        await Task.Delay(Timeout.Infinite, token);
    }
}
