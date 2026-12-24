using SuperCli.Attributes;

namespace SuperCli.Comparison;

public static class SuperCliProbe
{
    public static async Task<int> Main(string[] args)
    {
#if PROBE_RUN_ONCE
        return await RunOnce(args);
#else
        return await FullHost(args);
#endif
    }

    // These probes run serially. Keep the command result separate from stdout and host errors.
    internal static int CommandResult;

    public static async ValueTask<int> RunOnce(string[] args)
    {
        CommandResult = 0;
        var code = await CliApplication.RunOnceAsync(args);
        return code == 0 ? CommandResult : code;
    }

    public static async ValueTask<int> FullHost(string[] args)
    {
        CommandResult = 0;
        await using var app = CliApplication.CreateBuilder().Build();
        var code = await app.RunAsync(args);
        return code == 0 ? CommandResult : code;
    }
}

[Command("probe")]
internal sealed class Commands
{
    [Command("ping")]
    public void Ping() => SuperCliProbe.CommandResult = 5;

    [Command("deep level three ping")]
    public void DeepPing() => SuperCliProbe.CommandResult = 6;

    [Command("run")]
    public void Run(string str, int number, bool flag = false) =>
        SuperCliProbe.CommandResult = str == "hello world" && number == 13 && flag ? 7 : 3;
}
