using SuperCli.Attributes;
using SuperCli.Demo.Contracts;

namespace SuperCli.Demo;

internal sealed class HostInfo : IHostInfo
{
    public string Name => "SuperCli.Demo";
}

/// <summary>Call services exported by the demo plugin.</summary>
[Command("service")]
internal partial class ServiceCommands(IPluginGreeting? greeting = null)
{
    /// <summary>Ask the plugin to greet someone on behalf of this host.</summary>
    [Command("greet")]
    public void Greet([Argument] string name, CommandExecuteContext context)
    {
        if (greeting is null)
        {
            Console.Error.WriteLine("Install SuperCli.Demo.Plugin to run this command.");
            context.ExitCode = 1;
            return;
        }

        Console.WriteLine(greeting.Greet(name));
    }
}
