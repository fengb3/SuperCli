using Microsoft.Extensions.DependencyInjection;
using SuperCli.Demo.Contracts;

namespace SuperCli;

internal static partial class PluginServices
{
    static partial void Configure(IServiceCollection services)
    {
        services.ImportService<IHostInfo>();
        services.ExportSingleton<IPluginGreeting>(sp => new GreetingService(sp.GetRequiredService<IHostInfo>()));
    }
}

internal sealed class GreetingService(IHostInfo host) : IPluginGreeting
{
    public string Greet(string name) => $"Hello, {name}! Greetings from {host.Name}.";
}
