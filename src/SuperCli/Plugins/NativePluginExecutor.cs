using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

internal static class NativePluginExecutor
{
    // Native AOT shared libraries stay mapped until the process exits, including images
    // that do not export this version's connection entry point.
    private static readonly ConcurrentDictionary<string, Lazy<MappedModule>> Entries = new(PluginRegistry.PathComparer);

    private sealed class MappedModule(nint handle)
    {
        internal readonly Lazy<nint> ConnectEntry = new(() =>
            NativeLibrary.TryGetExport(handle, EntryPoint, out var address) ? address : 0);
    }

    internal static unsafe Endpoint Connect(PluginRegistration plugin, Endpoint host, HostOffers offers)
    {
        var library = plugin.LibraryPath;
        var pending = Entries.GetOrAdd(library, static path => new Lazy<MappedModule>(() => Load(path)));
        MappedModule module;
        try { module = pending.Value; }
        catch
        {
            Entries.TryRemove(new KeyValuePair<string, Lazy<MappedModule>>(library, pending));
            throw;
        }

        var entry = module.ConnectEntry.Value;
        if (entry == 0)
            throw new PluginConfigurationException($"Could not find export '{EntryPoint}' in native library '{library}'.");
        return PluginAbi.Connect((delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int>)entry,
            host, offers, plugin.Manifest.CatalogId);
    }

    private static MappedModule Load(string library)
    {
        try { return new MappedModule(NativeLibrary.Load(library)); }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            throw new PluginConfigurationException($"Could not load native library '{library}'.", ex);
        }
    }
}
