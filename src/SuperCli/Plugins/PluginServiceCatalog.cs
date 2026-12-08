using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;

namespace SuperCli.Plugins;

/// <summary>Strongly typed declarations emitted alongside the published catalog.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginServiceCatalog(string providerId, PluginServiceCatalog.Import[] imports, PluginServiceCatalog.Export[] exports)
{
    public sealed record Import(Type Contract, PluginImport Metadata);
    public sealed record Export(Type Contract, PluginExport Metadata);
    public string ProviderId { get; } = providerId;
    public Import[] Imports { get; } = imports;
    public Export[] Exports { get; } = exports;

    public PluginServiceCatalog WithStartup(PluginServiceCatalog startup)
    {
        var allExports = Exports.Concat(startup.Exports).ToArray();
        foreach (var group in allExports.GroupBy(e => (e.Contract, e.Metadata.Key)))
        {
            if (group.Count() > 1 && (group.Any(e => e.Metadata.Name == null) ||
                group.DistinctBy(e => e.Metadata.Name).Count() != group.Count()))
                throw new PluginConfigurationException($"Provider '{startup.ProviderId}' has ambiguous exports of contract '{group.First().Metadata.ContractId}'.");
        }
        return new(startup.ProviderId, Imports.Concat(startup.Imports).DistinctBy(i => i.Contract).ToArray(), allExports);
    }

    internal RegisteredServices Reconcile(IServiceCollection services)
    {
        var actual = ServiceRegistration.GetDeclarations(services);
        var expectedImports = Imports.ToDictionary(i => i.Contract);
        foreach (var type in actual.Imports)
            if (!expectedImports.Remove(type)) throw Mismatch(Identity(type));
        if (expectedImports.Count != 0) throw Mismatch(expectedImports.First().Value.Metadata.ContractId);

        var expected = Exports.ToDictionary(e => (e.Contract, e.Metadata.Key, e.Metadata.Name));
        var registered = new Dictionary<string, ServiceExportDeclaration>(StringComparer.Ordinal);
        foreach (var declaration in actual.Exports)
        {
            if (!expected.Remove((declaration.Contract, declaration.Key, declaration.Name), out var export) ||
                export.Metadata.Lifetime != declaration.Lifetime.ToString().ToLowerInvariant())
                throw Mismatch(Identity(declaration.Contract));
            registered.Add(export.Metadata.ExportId, declaration);
        }
        if (expected.Count != 0) throw Mismatch(expected.First().Value.Metadata.ContractId);
        return new(this, registered);
    }

    private static string Identity(Type type)
    {
        var assembly = type.Assembly.GetName();
        var token = Convert.ToHexStringLower(assembly.GetPublicKeyToken() ?? []);
        return $"{Uri.EscapeDataString(assembly.Name!)}:{token}:{Uri.EscapeDataString(type.FullName!)}";
    }

    private PluginConfigurationException Mismatch(string id) =>
        new($"Provider '{ProviderId}' executed service declarations that differ from its compiled catalog for contract '{id}'.");
}

internal sealed record RegisteredServices(PluginServiceCatalog Catalog, Dictionary<string, ServiceExportDeclaration> Exports)
{
    internal PluginAbi.Offer[] Offers(IEnumerable<string> importedContracts)
    {
        var imported = importedContracts.ToHashSet(StringComparer.Ordinal);
        return Catalog.Exports.Select(e => e.Metadata).Where(e => imported.Contains(e.ContractId))
            .Select(e => new PluginAbi.Offer(e.ContractId, e.Fingerprint, e.ExportId, e.Key, e.Name, e.Lifetime)).ToArray();
    }
}
