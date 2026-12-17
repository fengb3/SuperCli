using Microsoft.Extensions.DependencyInjection;
using SuperCli.Attributes;

namespace SuperCli.Benchmarks.Probe;

public static class ProbeHost
{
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
        if (args is not ["injected", ..]) return await CliApplication.RunOnceAsync(args);
#endif
        await using var app = Build(args is ["injected", ..] ? ServiceLifetime.Scoped : null);
        return await app.RunAsync(args);
    }
}

[Command("probe")]
internal sealed class ProbeCommands
{
    [Command("ping")]
    public int Ping() => 5;

    [Command("run")]
    public int Run(string str, int number, bool flag) =>
        str == "hello world" && number == 13 && flag ? 7 : 3;

    [Command("equal")]
    public int Equal(string text, int size, bool flag) =>
        text == "hello world" && size == 13 && flag ? 7 : 3;

    [Command("filtered"), CommandFilter<ProbeFilter>]
    public int Filtered(string str, int number, bool flag) =>
        str == "hello world" && number == 13 && flag ? 6 : 3;

    [Command("deep level three")]
    public sealed class DeepCommands
    {
        [Command("ping")]
        public int Ping() => 6;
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
    public int Run(string str, int number, bool flag) =>
        str == "hello world" && number == service.Number && flag ? 7 : 3;
}
