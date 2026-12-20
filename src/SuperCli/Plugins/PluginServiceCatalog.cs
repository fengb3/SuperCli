using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperCli.Plugins.Logging;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;

namespace SuperCli.Plugins;

/// <summary>Strongly typed declarations emitted alongside the published catalog.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginServiceCatalog(string providerId, PluginServiceCatalog.Import[] imports, PluginServiceCatalog.Export[] exports)
{
    public sealed record Import(Type Contract, PluginImport Metadata, Func<PluginServiceBinding, object>? Create, int Slots)
    {
        public Import(Type contract, PluginImport metadata) : this(contract, metadata, null, 0) { }
    }
    public sealed record Export(Type Contract, PluginExport Metadata, Func<object, PluginEndpoint.Instance>? Bind)
    {
        public Export(Type contract, PluginExport metadata) : this(contract, metadata, null) { }
    }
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
        if (Imports.Length == 0 && Exports.Length == 0 && actual.Imports.IsEmpty && actual.Exports.IsEmpty)
            return new(this, []);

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
    internal PluginEndpoint.Instance Bind(IServiceProvider provider, PluginAbi.BindRequest request)
    {
        var export = Catalog.Exports.First(e => e.Metadata.ExportId == request.ExportId);
        var bind = export.Bind ?? throw new PluginConfigurationException($"Rebuild the provider of contract '{request.ContractId}' with typed service support.");
        var value = Exports[request.ExportId].Resolve(provider);
        if (request.Category != null)
            value = new PluginLogContract(((ILoggerFactory)value).CreateLogger(request.Category));
        return bind(value);
    }

    internal void AddImports(IServiceCollection services, IEnumerable<PluginAbi.Offer> offers,
        Func<IServiceProvider, PluginServiceCatalog.Import, PluginAbi.Offer, PluginServiceBinding> binding)
    {
        var imports = Catalog.Imports.ToDictionary(i => i.Metadata.ContractId, StringComparer.Ordinal);
        foreach (var offer in offers.OrderBy(o => o.Name, StringComparer.Ordinal).ThenBy(o => o.ExportId, StringComparer.Ordinal))
        {
            if (!imports.TryGetValue(offer.ContractId, out var import)) continue;
            var lifetime = offer.Lifetime switch
            {
                "singleton" => ServiceLifetime.Singleton,
                "scoped" => ServiceLifetime.Scoped,
                "transient" => ServiceLifetime.Transient,
                _ => throw new PluginConfigurationException($"Invalid service lifetime '{offer.Lifetime}'.")
            };
            var create = import.Create ?? throw new PluginConfigurationException($"Rebuild the consumer of contract '{offer.ContractId}' with typed service support.");
            if (import.Contract == typeof(IPluginLog))
            {
                services.AddSingleton<PluginLogCategoryFactory>(sp =>
                {
                    var source = binding(sp, import, offer);
                    return category => (IPluginLog)create(source.ForCategory(category));
                });
                continue;
            }
            object Create(IServiceProvider sp) => create(binding(sp, import, offer));
            services.Add(offer.Key == null ? new ServiceDescriptor(import.Contract, Create, lifetime)
                : new ServiceDescriptor(import.Contract, offer.Key, (sp, _) => Create(sp), lifetime));
        }
    }

    internal PluginAbi.Offer[] Offers(IEnumerable<string> importedContracts)
    {
        var imported = importedContracts.ToHashSet(StringComparer.Ordinal);
        return Catalog.Exports.Select(e => e.Metadata).Where(e => imported.Contains(e.ContractId))
            .Select(e => new PluginAbi.Offer(e.ContractId, e.Fingerprint, e.ExportId, e.Key, e.Name, e.Lifetime)).ToArray();
    }
}
