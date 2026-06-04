using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Abstractions;

namespace SuperCli;

public class CliApplicationBuilder
{
    public IServiceCollection Services { get; }

    public CliApplicationBuilder()
    {
        Services = new ServiceCollection();
    }

    public CliApplication Build()
    {
        var entryAssembly = Assembly.GetEntryAssembly()!;
        var attr = entryAssembly.GetCustomAttribute<CommandRunnerTypeAttribute>();

        if (attr is not null)
        {
            Services.AddSingleton(typeof(ICommandRunner), attr.RunnerType);
        }

        return new CliApplication(Services.BuildServiceProvider());
    }
}
