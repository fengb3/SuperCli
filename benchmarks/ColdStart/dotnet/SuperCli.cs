using SuperCli;
using SuperCli.Attributes;

namespace ColdStart;

internal static class Adapter
{
    // Each process runs one command. Capture its result without stdout or context injection.
    internal static int CommandResult;

    internal static int Invoke(string[] args)
    {
#if FULL_HOST
        int code;
        var app = CliApplication.CreateBuilder().Build();
        try { code = app.RunAsync(args).GetAwaiter().GetResult(); }
        finally { app.DisposeAsync().GetAwaiter().GetResult(); }
#else
        var code = CliApplication.RunOnceAsync(args).GetAwaiter().GetResult();
#endif
        return code == 0 ? CommandResult : code;
    }
}

[Command("probe")]
internal sealed class Commands
{
    [Command("run")]
    public void Simple(string text) => Adapter.CommandResult = Work.Simple(text);

    [Command("batch run")]
    public void Complex(string source, string target, string format, int jobs,
        int retries, long limit, double ratio, int timeout, bool verbose = false, bool force = false) =>
        Adapter.CommandResult = Work.Complex(source, target, format, jobs, retries, limit, ratio, timeout, verbose, force);
}
