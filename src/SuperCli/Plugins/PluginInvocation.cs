using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

/// <summary>Runtime bridge used by the generated native export in a plugin assembly.</summary>
public static class PluginInvocation
{
    public static PluginEndpoint CreateEndpoint(IServiceCollection services, PluginServiceCatalog catalog, string catalogId,
        Endpoint host, HostOffers offers, Func<string[], Func<IServiceProvider, CommandExecuteContext, Task<int>>?> resolveCommand)
    {
        var registered = catalog.Reconcile(services);
        var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = offers.ValidateScopes });
        try { return new CommandEndpoint(root, registered, catalogId, host, offers, resolveCommand); }
        catch
        {
            DisposeProvider(root);
            throw;
        }
    }

    internal sealed class CommandEndpoint(ServiceProvider root, RegisteredServices services, string catalogId,
        Endpoint host, HostOffers offers, Func<string[], Func<IServiceProvider, CommandExecuteContext, Task<int>>?> resolve)
        : PluginEndpoint(services.Catalog.ProviderId, root, services.Catalog.Exports.Select(e =>
            new BindRequest(e.Metadata.ContractId, e.Metadata.Fingerprint, e.Metadata.ExportId)))
    {
        internal RegisteredServices Services { get; } = services;
        internal Endpoint Host { get; } = host;
        internal HostOffers Offers { get; } = offers;
        public override object OpenScope(object root, ulong peerScope) => ((IServiceProvider)root).CreateAsyncScope();
        public override void CloseScope(object scope) => DisposeProvider((AsyncServiceScope)scope);
        public override void CloseRoot(object root) => DisposeProvider((ServiceProvider)root);

        public override unsafe int Execute(Lease lease, ReadOnlySpan<byte> request, Call call)
        {
            var provider = ((AsyncServiceScope)lease.ScopeValue).ServiceProvider;
            using var chain = new PluginCallChain(provider, lease);
            return ExecuteRequest(request, PluginId, catalogId, provider, resolve,
                () => call.IsCancelled(call.SinkId) != 0);
        }
    }

    private static void DisposeProvider(IAsyncDisposable provider) =>
        Task.Run(async () => await provider.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();

    private static int ExecuteRequest(ReadOnlySpan<byte> buffer, string id, string catalogId, IServiceProvider provider,
        Func<string[], Func<IServiceProvider, CommandExecuteContext, Task<int>>?> resolveCommand, Func<bool> isCancelled)
    {
        string? commandName = null;
        try
        {
            var request = PluginRequest.Read(buffer);
            commandName = string.Join(" ", request.Path);
            if (request.CatalogId != catalogId)
                throw new PluginRequestException("Plugin catalog fingerprint does not match the request.");
            var command = resolveCommand(request.Path) ?? throw new PluginRequestException($"Unknown plugin command '{commandName}'.");

            // A synchronous ABI caller may hold a single-thread synchronization context.
            // Give async commands a thread-pool context before synchronously joining them.
            return Task.Run(() => RunAsync(request, commandName, command, provider, isCancelled)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            try { return ReportFailure(ex, id, commandName); }
            catch (Exception)
            {
                // Even reading a business exception's virtual Message can run plugin code.
                // Keep this last resort independent of both exceptions.
                try { Console.Error.WriteLine("Plugin '{0}' could not report its error for command '{1}'.", id, commandName ?? "(unknown)"); }
                catch (Exception) { }
                return 1;
            }
        }
    }

    private static int ReportFailure(Exception ex, string id, string? commandName)
    {
        if (ex is CommandExitException exit)
        {
            var message = exit.Message;
            if (message.Length != 0) WriteError(message);
            return exit.ExitCode;
        }
        if (ex is ArgumentParseException)
        {
            WriteError(ex.Message);
            return 1;
        }
        var location = commandName == null ? "" : $" command '{commandName}'";
        var reason = ex is PluginRequestException ? ex.Message : $"Unexpected {ex.GetType().Name}.";
        WriteError($"Plugin '{id}'{location} failed: {reason}");
        return 1;
    }

    private static async Task<int> RunAsync(PluginRequest request, string commandName,
        Func<IServiceProvider, CommandExecuteContext, Task<int>> command, IServiceProvider provider,
        Func<bool> isCancelled)
    {
        if (isCancelled()) return 130;
        using var cancellation = new CancellationTokenSource();
        using var stopPolling = new CancellationTokenSource();
        var polling = PollAsync(isCancelled, cancellation, stopPolling.Token);
        try
        {
            try
            {
                var context = provider.GetRequiredService<CommandExecuteContext>();
                context.Arguments = request.Args;
                context.CommandName = commandName;
                context.CommandDepth = request.Path.Length;
                context.OutputFormat = request.OutputFormat;
                context.CancellationToken = cancellation.Token;
                return await command(provider, context).ConfigureAwait(false);
            }
            finally
            {
                stopPolling.Cancel();
                // The host frees its invocation and buffer as soon as Execute returns.
                await polling.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The host may have cancelled between the last poll and the exception.
            // Recheck only after joining the poller to avoid concurrent host callbacks.
            if (cancellation.IsCancellationRequested || isCancelled()) return 130;
            throw;
        }
    }

    private static async Task PollAsync(Func<bool> isCancelled, CancellationTokenSource cancellation,
        CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                if (isCancelled())
                {
                    cancellation.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static void WriteError(string message)
    {
        // A closed pipe or a failing custom stderr writer must not unwind across the ABI.
        try { Console.Error.WriteLine(message); }
        catch (Exception) { }
    }
}
