using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;

namespace ColdStart;

internal static class Adapter
{
    internal static int Invoke(string[] args)
    {
        var app = new CommandLineApplicationBuilder().AddCommandsFromThisAssembly().Build();
        int code = app.RunAsync(args).GetAwaiter().GetResult();
        return code == 0 ? Environment.ExitCode : code;
    }
}

[Command("probe run")]
internal sealed partial class Simple : ICommand
{
    [CommandOption("text")] public required string Text { get; set; }

    public ValueTask ExecuteAsync(IConsole console)
    {
        Environment.ExitCode = Work.Simple(Text);
        return ValueTask.CompletedTask;
    }
}

[Command("probe batch run")]
internal sealed partial class Complex : ICommand
{
    [CommandOption("source")] public required string Source { get; set; }
    [CommandOption("target")] public required string Target { get; set; }
    [CommandOption("format")] public required string Format { get; set; }
    [CommandOption("jobs")] public required int Jobs { get; set; }
    [CommandOption("retries")] public required int Retries { get; set; }
    [CommandOption("limit")] public required long Limit { get; set; }
    [CommandOption("ratio")] public required double Ratio { get; set; }
    [CommandOption("timeout")] public required int Timeout { get; set; }
    [CommandOption("verbose")] public bool Verbose { get; set; }
    [CommandOption("force")] public bool Force { get; set; }

    public ValueTask ExecuteAsync(IConsole console)
    {
        Environment.ExitCode = Work.Complex(Source, Target, Format, Jobs, Retries, Limit, Ratio, Timeout, Verbose, Force);
        return ValueTask.CompletedTask;
    }
}
