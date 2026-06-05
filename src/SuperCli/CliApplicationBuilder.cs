using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

public class CliApplicationBuilder
{
    private static readonly List<Action<IServiceCollection>> _configureActions = [];

    public static void AddConfigure(Action<IServiceCollection> configure)
    {
        _configureActions.Add(configure);
    }

    public IServiceCollection Services { get; } = new ServiceCollection();

    public CliApplication Build()
    {
        foreach (var action in _configureActions)
        {
            action(Services);
        }

        return new CliApplication(Services.BuildServiceProvider());
    }
}
