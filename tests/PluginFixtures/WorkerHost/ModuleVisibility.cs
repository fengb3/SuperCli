using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FixtureWorker;

internal static class ModuleVisibility
{
    internal static bool Supported { get; } = Supports(RuntimeInformation.IsOSPlatform);

    // .NET enumerates native mappings on Windows and Linux. Darwin/BSD can return only the executable.
    internal static bool Supports(Func<OSPlatform, bool> isPlatform) =>
        isPlatform(OSPlatform.Windows) || isPlatform(OSPlatform.Linux);

    internal static void Expect(string name, bool loaded)
    {
        if (!Supported) return;
        using var process = Process.GetCurrentProcess();
        bool found = process.Modules.Cast<ProcessModule>().Any(module =>
            string.Equals(Path.GetFileNameWithoutExtension(module.FileName), name, StringComparison.OrdinalIgnoreCase));
        if (found != loaded) throw new InvalidOperationException($"Expected {name} loaded={loaded}, observed {found}.");
    }
}
