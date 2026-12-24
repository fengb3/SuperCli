using Microsoft.Extensions.DependencyInjection;
using SuperCli.Attributes;

namespace SuperCli.Benchmarks.Probe;

public static class ProbeHost
{
    // Serial probes use a result slot so plain commands can run without context injection or stdout.
    internal static int CommandResult;

    public static int ConsumeResult(int exitCode)
    {
        var result = CommandResult;
        CommandResult = 0;
        return exitCode == 0 ? result : exitCode;
    }

    public static CliApplication Build(ServiceLifetime? lifetime = null)
    {
        var builder = CliApplication.CreateBuilder();
        if (lifetime is { } value)
            builder.Services.Add(new ServiceDescriptor(typeof(ProbeService), typeof(ProbeService), value));
        return builder.Build();
    }

    public static async Task<int> Main(string[] args)
    {
#if PROBE_RUN_ONCE
        if (args is not ["injected", ..]) return ConsumeResult(await CliApplication.RunOnceAsync(args));
#endif
        await using var app = Build(args is ["injected", ..] ? ServiceLifetime.Scoped : null);
        return ConsumeResult(await app.RunAsync(args));
    }
}

[Command("probe")]
internal sealed class ProbeCommands
{
    [Command("ping")]
    public void Ping() => ProbeHost.CommandResult = 5;

    [Command("run")]
    public void Run(string str, int number, bool flag) =>
        ProbeHost.CommandResult = str == "hello world" && number == 13 && flag ? 7 : 3;

    [Command("equal")]
    public void Equal(string text, int size, bool flag) =>
        ProbeHost.CommandResult = text == "hello world" && size == 13 && flag ? 7 : 3;

    [Command("filtered"), CommandFilter<ProbeFilter>]
    public void Filtered(string str, int number, bool flag, CommandExecuteContext context) =>
        context.ExitCode = str == "hello world" && number == 13 && flag ? 6 : 3;

    [Command("deep level three")]
    public sealed class DeepCommands
    {
        [Command("ping")]
        public void Ping() => ProbeHost.CommandResult = 6;
    }
}

internal sealed class ProbeFilter : ICommandFilter
{
    public async Task HandleAsync(CommandExecuteContext context, Func<CommandExecuteContext, Task> next)
    {
        await next(context);
        // A skipped filter must fail the expected exit code check.
        context.ExitCode++;
    }
}

internal sealed class ProbeService
{
    public int Number { get; } = 13;
}

[Command("injected")]
internal sealed class InjectedCommands(ProbeService service)
{
    [Command("run")]
    public void Run(string str, int number, bool flag, CommandExecuteContext context) =>
        context.ExitCode = str == "hello world" && number == service.Number && flag ? 7 : 3;
}
