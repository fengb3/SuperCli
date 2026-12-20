using ConsoleAppFramework;

namespace ColdStart;

internal static class Adapter
{
    internal static int Invoke(string[] args)
    {
        var app = ConsoleApp.Create();
        app.Add<Commands>("probe");
        app.Run(args);
        return Environment.ExitCode;
    }
}

internal sealed class Commands
{
    [Command("run")]
    public int Simple(string text) => Work.Simple(text);

    [Command("batch run")]
    public int Complex(string source, string target, string format, int jobs,
        int retries, long limit, double ratio, int timeout, bool verbose = false, bool force = false) =>
        Work.Complex(source, target, format, jobs, retries, limit, ratio, timeout, verbose, force);
}
