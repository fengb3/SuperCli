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
        // This command-only bridge predates compiled service catalogs. Its connections offer no host services.
        var host = new RegisteredServices(new PluginServiceCatalog("Host", [], []), []);
        return new PluginApplicationSession(createHostCatalog(), providers, host, Services).Commands;
    }

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public PluginApplicationSession BuildPluginSession(Func<HostCommandCatalog> createHostCatalog,
        PluginServiceCatalog catalog, Func<ServiceDescriptor, ServiceDescriptor> forRun) =>
        BuildPluginSession(createHostCatalog, catalog, forRun, null);

    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public PluginApplicationSession BuildPluginSession(Func<HostCommandCatalog> createHostCatalog,
        PluginServiceCatalog catalog, Func<ServiceDescriptor, ServiceDescriptor> forRun, ServiceProviderOptions? options)
    {
        var providers = Plugins.Snapshot(out var enabled);
        var registered = catalog.Reconcile(Services);
        var registrations = Services.Select(descriptor => enabled ? forRun(descriptor) : descriptor);
        return new PluginApplicationSession(enabled ? createHostCatalog() : null, providers, registered, registrations, options);
    }

    /// <summary>Registers plugin manifests from a directory, manifest, or native library path.</summary>
    public CliApplicationBuilder LoadPlugin(string path)
    {
        Plugins.Load(path);
        return this;
    }
}
