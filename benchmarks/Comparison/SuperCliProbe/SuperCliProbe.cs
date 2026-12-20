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

    public static ValueTask<int> RunOnce(string[] args) => CliApplication.RunOnceAsync(args);

    public static async ValueTask<int> FullHost(string[] args)
    {
        await using var app = CliApplication.CreateBuilder().Build();
        return await app.RunAsync(args);
    }
}

[Command("probe")]
internal sealed class Commands
{
    [Command("ping")]
    public int Ping() => 5;

    [Command("deep level three ping")]
    public int DeepPing() => 6;

    [Command("run")]
    public int Run(string str, int number, bool flag = false) =>
        str == "hello world" && number == 13 && flag ? 7 : 3;
}
