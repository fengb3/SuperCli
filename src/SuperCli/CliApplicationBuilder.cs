using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;

namespace SuperCli;

public class CliApplicationBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();

    internal PluginRegistry Plugins { get; } = new();

    /// <summary>Registers plugin manifests from a directory, manifest, or native library path.</summary>
    public CliApplicationBuilder LoadPlugin(string path)
    {
        Plugins.Load(path);
        return this;
    }
}
