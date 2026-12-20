using ConsoleAppFramework;

namespace SuperCli.Comparison;

public static class CafProbe
{
    public static int Main(string[] args)
    {
        var app = ConsoleApp.Create();
        app.Add<ProbeCommands>("probe");

        // CAF writes command results to the process exit code. Keep the benchmark worker's own code intact.
        var previous = Environment.ExitCode;
        try
        {
            app.Run(args);
            return Environment.ExitCode;
        }
        finally
        {
            Environment.ExitCode = previous;
        }
    }
}

internal sealed class ProbeCommands
{
    public int Ping() => 5;

    [Command("deep level three ping")]
    public int DeepPing() => 6;

    public int Run(string str, int number, bool flag = false) =>
        str == "hello world" && number == 13 && flag ? 7 : 3;
}
