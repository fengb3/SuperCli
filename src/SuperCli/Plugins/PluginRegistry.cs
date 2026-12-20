using SuperCli.Exceptions;

namespace SuperCli.Plugins;

internal sealed record PluginRegistration(string ManifestPath, string LibraryPath, PluginManifest Manifest);

internal sealed class PluginRegistry
{
    private const string ManifestSuffix = ".supercli.json";
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly object gate = new();
    // Loading even an empty directory enables plugin routing.
    private Dictionary<string, PluginRegistration>? registrations;

    internal bool IsEnabled
    {
        get
        {
            lock (gate)
            {
                return registrations != null;
            }
        }
    }

    internal void Load(string path)
    {
        var batch = ReadBatch(path);
        lock (gate)
        {
            registrations ??= new(PathComparer);
            foreach (var plugin in batch)
            {
                registrations.TryAdd(plugin.ManifestPath, plugin);
            }
        }
    }

    internal PluginRegistration[] Snapshot() => Snapshot(out _);

    internal PluginRegistration[] Snapshot(out bool enabled)
    {
        lock (gate)
        {
            enabled = registrations != null;
            if (registrations is not { Count: > 0 }) return [];
            return registrations.Values.OrderBy(p => p.Manifest.Id, StringComparer.Ordinal).ToArray();
        }
    }

    private static PluginRegistration[] ReadBatch(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            throw new PluginConfigurationException($"Invalid plugin path '{path}'.", exception);
        }

        if (Directory.Exists(fullPath))
        {
            try
            {
                return Directory.EnumerateFiles(fullPath, "*" + ManifestSuffix)
                    .Concat(Directory.EnumerateDirectories(fullPath)
                        .SelectMany(directory => Directory.EnumerateFiles(directory, "*" + ManifestSuffix)))
                    .Select(ReadRegistration)
                    .ToArray();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                throw new PluginConfigurationException($"Could not scan plugin directory '{fullPath}'.", exception);
            }
        }

        if (!File.Exists(fullPath))
            throw new PluginConfigurationException($"Plugin path '{fullPath}' does not exist.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (fullPath.EndsWith(ManifestSuffix, comparison))
            return [ReadRegistration(fullPath)];

        var extension = Path.GetExtension(fullPath);
        if (!PathComparer.Equals(extension, ".dll") && !PathComparer.Equals(extension, ".so") &&
            !PathComparer.Equals(extension, ".dylib"))
        {
            throw new PluginConfigurationException($"Plugin path '{fullPath}' is not a manifest or native library.");
        }

        var manifestPath = Path.ChangeExtension(fullPath, ManifestSuffix);
        var registration = ReadRegistration(manifestPath);
        if (!PathComparer.Equals(fullPath, registration.LibraryPath))
        {
            throw new PluginConfigurationException(
                $"Plugin manifest '{manifestPath}' declares library '{registration.LibraryPath}', which does not match '{fullPath}'.");
        }

        return [registration];
    }

    private static PluginRegistration ReadRegistration(string manifestPath)
    {
        var manifest = PluginManifest.Read(manifestPath);
        var libraryPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, manifest.Library);
        if (!File.Exists(libraryPath))
        {
            throw new PluginConfigurationException(
                $"Plugin manifest '{manifestPath}' declares library '{libraryPath}', which does not exist.");
        }

        return new PluginRegistration(manifestPath, libraryPath, manifest);
    }
}
