using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;

namespace SuperCli;

public class CliApplicationBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();

    internal PluginRegistry Plugins { get; } = new();

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public PluginCommandTree? CreatePluginTree(Func<HostCommandCatalog> createHostCatalog)
        => Plugins.IsEnabled ? new PluginCommandTree(createHostCatalog(), Plugins.Snapshot()) : null;

    /// <summary>Registers plugin manifests from a directory, manifest, or native library path.</summary>
    public CliApplicationBuilder LoadPlugin(string path)
    {
        Plugins.Load(path);
        return this;
    }
}
