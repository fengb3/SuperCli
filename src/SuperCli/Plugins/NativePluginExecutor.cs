using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SuperCli.Plugins;

internal static class NativePluginExecutor
{
    private const string ExportName = "supercli_execute_v1";
    private sealed record Entry(nint Address, string? Error);

    // Registrations supply absolute, normalized paths. Each loaded library remains process-owned.
    private static readonly ConcurrentDictionary<string, Lazy<Entry>> Entries = new(PluginRegistry.PathComparer);

    internal static unsafe int Execute(PluginRegistration plugin, string[] path, string[] args,
        string outputFormat, CancellationToken token)
    {
        var entry = Entries.GetOrAdd(plugin.LibraryPath, static library =>
            new Lazy<Entry>(() => Load(library))).Value;
        if (entry.Error != null)
        {
            Console.Error.WriteLine($"Plugin '{plugin.Manifest.Id}' ({plugin.ManifestPath}): {entry.Error} '{plugin.LibraryPath}'.");
            return 1;
        }

        var request = new PluginRequest(plugin.Manifest.CatalogId, path, args, outputFormat).ToUtf8();
        var execute = (delegate* unmanaged[Cdecl]<byte*, int, delegate* unmanaged[Cdecl]<void*, int>, void*, int>)entry.Address;
        var invocation = GCHandle.Alloc(token);
        try
        {
            fixed (byte* buffer = request)
                return execute(buffer, request.Length, &IsCancelled, (void*)GCHandle.ToIntPtr(invocation));
        }
        finally
        {
            invocation.Free();
        }
    }

    private static Entry Load(string library)
    {
        nint handle;
        try
        {
            handle = NativeLibrary.Load(library);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            return new(0, "Could not load native library");
        }
        try
        {
            return new(NativeLibrary.GetExport(handle, ExportName), null);
        }
        catch (EntryPointNotFoundException)
        {
            return new(0, $"Could not find export '{ExportName}' in native library");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int IsCancelled(void* invocation) =>
        ((CancellationToken)GCHandle.FromIntPtr((nint)invocation).Target!).IsCancellationRequested ? 1 : 0;
}
