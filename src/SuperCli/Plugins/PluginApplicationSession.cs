using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

/// <summary>Owns the host container and its lazy, application-local native connections.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginApplicationSession : IAsyncDisposable
{
    private readonly ServiceProvider root;
    private readonly ConcurrentDictionary<string, Lazy<Connection>> connections = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? closed;
    private int active;
    internal RegisteredServices HostServices { get; }
    internal PluginRegistration[] Providers { get; }
    public IServiceProvider Services => root;
    public PluginCommandTree? Commands { get; }

    internal PluginApplicationSession(HostCommandCatalog? commands, PluginRegistration[] providers,
        RegisteredServices hostServices, IServiceCollection registrations)
    {
        Providers = providers;
        HostServices = hostServices;
        Commands = commands == null ? null : new PluginCommandTree(commands, providers, this);
        root = registrations.BuildServiceProvider();
    }

    public static IDisposable EnterLocalCommand(IServiceProvider services) => new PluginCallChain(services);

    public Run EnterRun()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed != null, this);
            active++;
            return new Run(this);
        }
    }

    public sealed class Run : IDisposable
    {
        private PluginApplicationSession? session;
        internal Run(PluginApplicationSession owner) => session = owner;

        public Task<int> DispatchAsync(IServiceProvider services, CommandExecuteContext context,
            string[] args, CancellationToken token, Action? validateRequired) =>
            session!.Commands!.DispatchRunAsync(services, context, args, token, validateRequired);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref session, null) is not { } app) return;
            lock (app.gate)
                if (--app.active == 0 && app.closed != null) app.drained.TrySetResult();
        }
    }

    internal Connection GetConnection(PluginRegistration plugin)
    {
        var entry = connections.GetOrAdd(plugin.Manifest.Id, _ => new Lazy<Connection>(() => new Connection(this, plugin)));
        try { return entry.Value; }
        catch
        {
            connections.TryRemove(new KeyValuePair<string, Lazy<Connection>>(plugin.Manifest.Id, entry));
            throw;
        }
    }

    internal sealed class HostEndpoint(string id, IServiceProvider root, Offer[] offers)
        : PluginEndpoint(id, root, offers.Select(o => new BindRequest(o.ContractId, o.Fingerprint, o.ExportId)));

    internal sealed unsafe class Connection : IDisposable
    {
        internal HostEndpoint Local { get; }
        internal Endpoint Peer { get; }
        private readonly Endpoint host;

        internal Connection(PluginApplicationSession session, PluginRegistration plugin)
        {
            var offers = session.HostServices.Offers(plugin.Manifest.Imports.Select(i => i.ContractId));
            Local = new HostEndpoint(session.HostServices.Catalog.ProviderId, session.Services, offers);
            host = Local.Publish();
            try { Peer = NativePluginExecutor.Connect(plugin, host, new(offers, false)); }
            catch { Close(host); throw; }
        }

        internal int Execute(PluginCallChain chain, byte[] request, CancellationToken token)
        {
            using var sink = new PluginCallSink(token);
            var opening = sink.CreateCall(chain: chain.Id);
            ulong local = Local.ReserveScope(chain.Services);
            ulong remote = 0;
            try
            {
                ulong output = 0;
                int status = Peer.Table->OpenScope(Peer.Connection, local, &opening, &output);
                if (status == Success) remote = output;
                sink.ThrowIfFailed(status);
                Local.PairScope(local, remote);
                var call = sink.CreateCall(local, opening.Chain);
                using var admission = Local.EnterScope(call);
                call.Scope = remote;
                fixed (byte* data = request)
                {
                    var bytes = new Slice { Data = data, Count = request.Length };
                    int exit = 0;
                    sink.ThrowIfFailed(Peer.Table->Execute(Peer.Connection, remote, &bytes, &call, &exit));
                    return exit;
                }
            }
            finally
            {
                try { if (remote != 0) CloseScope(Peer, remote); }
                finally { CloseScope(host, local); }
            }
        }

        private static void CloseScope(Endpoint endpoint, ulong scope)
        {
            using var sink = new PluginCallSink();
            var call = sink.CreateCall();
            sink.ThrowIfFailed(endpoint.Table->CloseScope(endpoint.Connection, scope, &call));
        }

        private static void Close(Endpoint endpoint)
        {
            using var sink = new PluginCallSink();
            var call = sink.CreateCall();
            sink.ThrowIfFailed(endpoint.Table->Close(endpoint.Connection, &call));
        }

        public void Dispose()
        {
            try { Close(Peer); }
            finally { Close(host); }
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (closed != null) return new(closed.Task);
            closed = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (active == 0) drained.TrySetResult();
        }
        _ = DisposeAfterRunsAsync(completion);
        return new(completion.Task);
    }

    private async Task DisposeAfterRunsAsync(TaskCompletionSource completion)
    {
        var errors = new List<Exception>();
        await drained.Task.ConfigureAwait(false);
        foreach (var entry in connections.Values)
        {
            try { if (entry.IsValueCreated) entry.Value.Dispose(); }
            catch (Exception ex) { errors.Add(ex); }
        }
        try { await root.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { errors.Add(ex); }
        if (errors.Count == 0) completion.TrySetResult();
        else completion.TrySetException(errors);
    }
}

/// <summary>The command's current DI provider and call identity flow across asynchronous continuations.</summary>
internal sealed class PluginCallChain : IDisposable
{
    private static readonly AsyncLocal<PluginCallChain?> Active = new();
    private readonly PluginCallChain? previous = Active.Value;
    private volatile bool ended;
    internal static PluginCallChain? Current => Active.Value is { ended: false } chain ? chain : null;
    internal ulong Id { get; }
    internal IServiceProvider Services { get; }
    internal PluginEndpoint.Lease? Incoming { get; }

    internal PluginCallChain(IServiceProvider services, PluginEndpoint.Lease? incoming = null)
    {
        Id = incoming?.Chain ?? PluginIds.Next();
        Services = services;
        Incoming = incoming;
        Active.Value = this;
    }

    public void Dispose()
    {
        ended = true;
        Active.Value = previous;
    }
}
