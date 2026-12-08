using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins;

namespace SuperCli;

public class CliApplicationBuilder
{
    public IServiceCollection Services { get; } = new ServiceCollection();

    internal PluginRegistry Plugins { get; } = new();

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public PluginCommandTree? CreatePluginTree(Func<HostCommandCatalog> createHostCatalog)
    {
        var providers = Plugins.Snapshot(out var enabled);
        if (!enabled) return null;
        var catalog = new PluginServiceCatalog("Host", [], []);
        return new PluginApplicationSession(createHostCatalog(), providers, catalog.Reconcile(Services), Services).Commands;
    }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public PluginApplicationSession BuildPluginSession(Func<HostCommandCatalog> createHostCatalog,
        PluginServiceCatalog catalog, Func<ServiceDescriptor, ServiceDescriptor> forRun)
    {
        var providers = Plugins.Snapshot(out var enabled);
        var registered = catalog.Reconcile(Services);
        IServiceCollection registrations = new ServiceCollection();
        foreach (var descriptor in Services)
            registrations.Add(enabled ? forRun(descriptor) : descriptor);
        return new PluginApplicationSession(enabled ? createHostCatalog() : null, providers, registered, registrations);
    }

    /// <summary>Registers plugin manifests from a directory, manifest, or native library path.</summary>
    public CliApplicationBuilder LoadPlugin(string path)
    {
        Plugins.Load(path);
        return this;
    }
}
