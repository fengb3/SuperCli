using Microsoft.Extensions.DependencyInjection;

namespace SuperCli;

public class CliApplicationBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();
}
