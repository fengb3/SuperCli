using System.Runtime.InteropServices;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

internal static class NativePluginExecutor
{
    // A successful module remains process-owned because its unmanaged entry points and
    // type-associated tables may still be used by another application.
    private static readonly Dictionary<string, nint> Entries = new(PluginRegistry.PathComparer);

    internal static unsafe Endpoint Connect(PluginRegistration plugin, Endpoint host, HostOffers offers)
    {
        nint entry;
        lock (Entries)
        {
            if (!Entries.TryGetValue(plugin.LibraryPath, out entry))
            {
                entry = Load(plugin.LibraryPath);
                Entries.Add(plugin.LibraryPath, entry);
            }
        }
        return PluginAbi.Connect((delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int>)entry,
            host, offers, plugin.Manifest.CatalogId);
    }

    private static nint Load(string library)
    {
        nint handle;
        try { handle = NativeLibrary.Load(library); }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            throw new PluginConfigurationException($"Could not load native library '{library}'.", ex);
        }
        if (NativeLibrary.TryGetExport(handle, EntryPoint, out var entry)) return entry;
        NativeLibrary.Free(handle);
        throw new PluginConfigurationException($"Could not find export '{EntryPoint}' in native library '{library}'.");
    }
}
