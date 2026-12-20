using SuperCli;
using SuperCli.Attributes;

namespace ColdStart;

internal static class Adapter
{
    internal static int Invoke(string[] args)
    {
#if FULL_HOST
        var app = CliApplication.CreateBuilder().Build();
        try { return app.RunAsync(args).GetAwaiter().GetResult(); }
        finally { app.DisposeAsync().GetAwaiter().GetResult(); }
#else
        return CliApplication.RunOnceAsync(args).GetAwaiter().GetResult();
#endif
    }
}

[Command("probe")]
internal sealed class Commands
{
    [Command("run")]
    public int Simple(string text) => Work.Simple(text);

    [Command("batch run")]
    public int Complex(string source, string target, string format, int jobs,
        int retries, long limit, double ratio, int timeout, bool verbose = false, bool force = false) =>
        Work.Complex(source, target, format, jobs, retries, limit, ratio, timeout, verbose, force);
}
