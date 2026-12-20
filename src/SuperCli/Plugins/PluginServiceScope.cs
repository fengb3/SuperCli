using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

/// <summary>A DI scope and the remote scopes opened on its behalf.</summary>
public sealed class PluginServiceScope : IAsyncDisposable
{
    private readonly ScopeDirectory directory;
    private readonly AsyncServiceScope? container;
    private ConcurrentDictionary<ServiceChannel, Lazy<ScopePair>>? pairs;
    private readonly object gate = new();
    private Dictionary<ulong, int>? chains;
    private TaskCompletionSource? drained;
    private TaskCompletionSource? closed;

    public IServiceProvider ServiceProvider { get; }
    internal ulong PeerScope { get; }
    internal bool IsRoot => ReferenceEquals(directory.Root, this);
    internal ScopeDirectory Directory => directory;

    internal PluginServiceScope(ScopeDirectory directory, IServiceProvider provider, AsyncServiceScope? container, ulong peer)
    {
        this.directory = directory;
        this.container = container;
        ServiceProvider = provider;
        PeerScope = peer;
    }

    internal IDisposable Enter(ulong chain)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed != null && chains?.ContainsKey(chain) != true, this);
            chains ??= [];
            chains[chain] = chains.GetValueOrDefault(chain) + 1;
        }
        return new Admission(this, chain);
    }

    internal void CheckOpen(ulong chain)
    {
        lock (gate) ObjectDisposedException.ThrowIf(closed != null && chains?.ContainsKey(chain) != true, this);
    }

    internal bool ContainsChain(ulong chain)
    {
        lock (gate) return chains?.ContainsKey(chain) == true;
    }

    private sealed class Admission(PluginServiceScope scope, ulong chain) : IDisposable
    {
        public void Dispose()
        {
            lock (scope.gate)
            {
                var chains = scope.chains!;
                if (--chains[chain] == 0) chains.Remove(chain);
                if (chains.Count == 0) scope.drained?.TrySetResult();
            }
        }
    }

    internal ScopePair Pair(ServiceChannel channel)
    {
        if (IsRoot) return default;
        if (PeerScope != 0) return new(channel.Local.FindPeerScope(PeerScope), PeerScope);
        var cache = LazyInitializer.EnsureInitialized(ref pairs, static () => new());
        var lazy = cache.GetOrAdd(channel, c => new(() => c.Open(this)));
        try { return lazy.Value; }
        catch
        {
            cache.TryRemove(new KeyValuePair<ServiceChannel, Lazy<ScopePair>>(channel, lazy));
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (closed != null) return new(closed.Task);
            closed = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (chains is { Count: > 0 }) drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = CloseAsync(completion);
        return new(completion.Task);
    }

    private async Task CloseAsync(TaskCompletionSource completion)
    {
        if (drained != null) await drained.Task.ConfigureAwait(false);
        List<Exception>? errors = null;
        if (pairs != null)
        {
            foreach (var (channel, pair) in pairs)
            {
                try { if (pair.IsValueCreated) channel.Close(pair.Value); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        try { if (container.HasValue) await container.Value.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        directory.Remove(this);
        if (errors == null) completion.SetResult();
        else completion.SetException(errors);
    }
}

internal sealed class ScopeDirectory
{
    private readonly ConcurrentDictionary<IServiceProvider, PluginServiceScope> scopes = new(ReferenceEqualityComparer.Instance);
    internal PluginServiceScope Root { get; private set; } = null!;
    internal PluginApplicationSession? Application { get; init; }
    internal IEnumerable<PluginServiceScope> Children => scopes.Values.Where(s => !s.IsRoot);

    internal void AttachRoot(IServiceProvider root)
    {
        var provider = root.GetRequiredService<IServiceProvider>();
        Root = new(this, provider, null, 0);
        scopes[provider] = Root;
    }

    internal PluginServiceScope Create(ulong peer = 0)
    {
        var container = Root.ServiceProvider.CreateAsyncScope();
        var scope = new PluginServiceScope(this, container.ServiceProvider, container, peer);
        scopes[scope.ServiceProvider] = scope;
        return scope;
    }

    internal PluginServiceScope Find(IServiceProvider provider) => scopes.TryGetValue(provider, out var scope)
        ? scope : throw new InvalidOperationException("Resolve plugin services within an application or command scope.");
    internal bool Owns(IServiceProvider provider) => scopes.ContainsKey(provider);
    internal void Remove(PluginServiceScope scope) =>
        scopes.TryRemove(new KeyValuePair<IServiceProvider, PluginServiceScope>(scope.ServiceProvider, scope));
}

internal readonly record struct ScopePair(ulong Local, ulong Remote);

internal unsafe sealed class ServiceChannel(PluginEndpoint local, Func<Endpoint> host, Endpoint peer)
{
    internal PluginEndpoint Local => local;
    internal Endpoint Peer => peer;

    internal ScopePair Open(PluginServiceScope scope)
    {
        using var sink = new PluginCallSink();
        // Opening a binding owner's scope is a management operation. The active business
        // chain may already be executing in a different paired scope on this connection.
        var call = sink.CreateCall();
        ulong reserved = local.ReserveScope(scope);
        ulong remote = 0;
        try
        {
            ulong output = 0;
            int status = peer.Table->OpenScope(peer.Connection, reserved, &call, &output);
            if (status == Success) remote = output;
            sink.ThrowIfFailed(status);
            local.PairScope(reserved, remote);
            return new(reserved, remote);
        }
        catch
        {
            Close(new(reserved, remote));
            throw;
        }
    }

    internal void Close(ScopePair pair)
    {
        try { if (pair.Remote != 0) ClosePeer(pair.Remote); }
        finally { CloseScope(host(), pair.Local); }
    }

    // A close owns the peer's synchronous DI cleanup and its log callbacks until it returns.
    // Only root logging binds and slots may use this host-issued chain.
    internal void ClosePeer(ulong scope = 0)
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        local.AllowCleanupLogs(call.Chain);
        try
        {
            int status = scope == 0 ? peer.Table->Close(peer.Connection, &call)
                : peer.Table->CloseScope(peer.Connection, scope, &call);
            sink.ThrowIfFailed(status);
        }
        finally { local.RevokeCleanupLogs(call.Chain); }
    }

    private static void CloseScope(Endpoint endpoint, ulong scope)
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        sink.ThrowIfFailed(endpoint.Table->CloseScope(endpoint.Connection, scope, &call));
    }
}
