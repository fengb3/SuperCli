using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;

namespace SuperCli.Comparison;

public static class CliFxProbe
{
    public static Task<int> Main(string[] args) => Run(args, null);

    public static async Task<int> Run(string[] args, IReadOnlyDictionary<string, string>? environment)
    {
        // CliFx commands return ValueTask. Restore the exit code between serial benchmark calls.
        var previous = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            var app = new CommandLineApplicationBuilder().AddCommandsFromThisAssembly().Build();
            var code = environment == null ? await app.RunAsync(args) : await app.RunAsync(args, environment);
            return code == 0 ? Environment.ExitCode : code;
        }
        finally
        {
            Environment.ExitCode = previous;
        }
    }
}

internal abstract class ProbeCommand : ICommand
{
    protected abstract int Run();

    public ValueTask ExecuteAsync(IConsole console)
    {
        Environment.ExitCode = Run();
        return ValueTask.CompletedTask;
    }
}

[Command("probe ping")]
internal sealed partial class Ping : ProbeCommand
{
    protected override int Run() => 5;
}

[Command("probe deep level three ping")]
internal sealed partial class DeepPing : ProbeCommand
{
    protected override int Run() => 6;
}

[Command("probe run")]
internal sealed partial class Arguments : ProbeCommand
{
    [CommandOption("str")] public required string Str { get; set; }
    [CommandOption("number")] public required int Number { get; set; }
    [CommandOption("flag")] public bool Flag { get; set; }

    protected override int Run() => Str == "hello world" && Number == 13 && Flag ? 7 : 3;
}
