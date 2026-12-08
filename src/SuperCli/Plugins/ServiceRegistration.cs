using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SuperCli.Plugins.Logging;

namespace SuperCli;

/// <summary>Declares services shared between a host and its plugins.</summary>
public static class ServiceRegistration
{
    private static readonly ConditionalWeakTable<IServiceCollection, Declarations> Registrations = new();

    /// <summary>Imports available keyed and unkeyed exports of the contract.</summary>
    public static IServiceCollection ImportService<T>(this IServiceCollection services) where T : class
        => RegisterImport(services, UserContract<T>(nameof(ImportHostLogging)));

    private static IServiceCollection RegisterImport(IServiceCollection services, Type contract)
    {
        ArgumentNullException.ThrowIfNull(services);
        ValidateContract(contract);

        var declarations = Registrations.GetOrCreateValue(services);
        lock (declarations)
        {
            declarations.Imports.Add(contract);
        }

        return services;
    }

    /// <summary>Makes the host logger factory available to plugins that import logging.</summary>
    public static IServiceCollection ExportPluginLogging(this IServiceCollection services)
        => RegisterExport(services, typeof(IPluginLog), sp => sp.GetRequiredService<ILoggerFactory>(),
            null, null, ServiceLifetime.Singleton);

    /// <summary>Resolves plugin loggers through the host logging pipeline.</summary>
    public static IServiceCollection ImportHostLogging(this IServiceCollection services)
        => RegisterImport(services, typeof(IPluginLog));

    /// <summary>Exports a singleton resolved from the provider's existing services.</summary>
    public static IServiceCollection ExportSingleton<T>(this IServiceCollection services,
        Func<IServiceProvider, T> resolve, string? key = null, string? name = null) where T : class
        => Export(services, resolve, key, name, ServiceLifetime.Singleton);

    /// <summary>Exports a scoped service resolved from the provider's existing services.</summary>
    public static IServiceCollection ExportScoped<T>(this IServiceCollection services,
        Func<IServiceProvider, T> resolve, string? key = null, string? name = null) where T : class
        => Export(services, resolve, key, name, ServiceLifetime.Scoped);

    /// <summary>Exports a transient service resolved from the provider's existing services.</summary>
    public static IServiceCollection ExportTransient<T>(this IServiceCollection services,
        Func<IServiceProvider, T> resolve, string? key = null, string? name = null) where T : class
        => Export(services, resolve, key, name, ServiceLifetime.Transient);

    internal static (ImmutableArray<Type> Imports, ImmutableArray<ServiceExportDeclaration> Exports)
        GetDeclarations(IServiceCollection services)
    {
        if (!Registrations.TryGetValue(services, out var declarations))
            return ([], []);

        lock (declarations)
        {
            return ([.. declarations.Imports], [.. declarations.Exports]);
        }
    }

    private static IServiceCollection Export<T>(IServiceCollection services, Func<IServiceProvider, T> resolve,
        string? key, string? name, ServiceLifetime lifetime) where T : class
        => RegisterExport(services, UserContract<T>(nameof(ExportPluginLogging)), resolve, key, name, lifetime);

    private static IServiceCollection RegisterExport(IServiceCollection services, Type contract,
        Func<IServiceProvider, object> resolve, string? key, string? name, ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolve);
        ValidateContract(contract);
        if (key is { Length: 0 }) throw new ArgumentException("A service export key must be non-empty.", nameof(key));
        if (name is { Length: 0 }) throw new ArgumentException("A service export name must be non-empty.", nameof(name));

        var declarations = Registrations.GetOrCreateValue(services);
        lock (declarations)
        {
            declarations.Exports.Add(new ServiceExportDeclaration(contract, key, name, lifetime, resolve));
        }

        return services;
    }

    private static Type UserContract<T>(string loggingRegistration)
    {
        if (typeof(T) == typeof(IPluginLog))
            throw new ArgumentException($"The SDK reserves '{typeof(IPluginLog)}' for plugin logging. Use {loggingRegistration}().");
        return typeof(T);
    }

    private static void ValidateContract(Type contract)
    {
        if (!contract.IsInterface || !contract.IsVisible || contract.IsGenericType)
            throw new ArgumentException($"Service contract '{contract}' must be a public non-generic interface.");
    }

    private sealed class Declarations
    {
        public HashSet<Type> Imports { get; } = [];
        public List<ServiceExportDeclaration> Exports { get; } = [];
    }
}

internal sealed record ServiceExportDeclaration(Type Contract, string? Key, string? Name,
    ServiceLifetime Lifetime, Func<IServiceProvider, object> Resolve);
