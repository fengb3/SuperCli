using Microsoft.Extensions.DependencyInjection;
using SuperCli.Abstractions;

namespace SuperCli;

public partial class CliApplication
{
    private readonly IServiceProvider _serviceProvider;

    internal CliApplication(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public static CliApplicationBuilder CreateBuilder() => new();

    public int Run(string[] args)
    {
        var runner = _serviceProvider.GetService<ICommandRunner>();

        if (runner is null)
        {
            Console.Error.WriteLine("No command runner registered.");
            return 1;
        }

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        runner.Dispatch(_serviceProvider, args, cts.Token);
        return Environment.ExitCode;
    }
}
