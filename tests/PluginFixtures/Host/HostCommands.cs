using SuperCli.Attributes;

namespace FixtureHost;

/// <summary>Arithmetic commands</summary>
[Command("calc")]
internal partial class HostCommands
{
    /// <summary>Add two integers</summary>
    [Command("add")]
    public void Add(int x, int y) => Console.WriteLine(x + y);
}
