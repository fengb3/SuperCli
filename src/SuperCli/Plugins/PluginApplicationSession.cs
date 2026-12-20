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
    private ConcurrentDictionary<string, Lazy<Connection>>? connections;
    private readonly object gate = new();
    private TaskCompletionSource? drained;
    private TaskCompletionSource? closed;
    private int active;
    private volatile ScopeDirectory? scopes;
    private BindingWaitGraph? bindingWaits;
    private readonly bool validateScopes;
    private readonly Func<PluginRegistration, Endpoint, HostOffers, Endpoint> connect;
    internal RegisteredServices HostServices { get; }
    internal BindingWaitGraph BindingWaits => LazyInitializer.EnsureInitialized(ref bindingWaits, static () => new());
    internal PluginRegistration[] Providers { get; }
    public IServiceProvider Services => root;
    public PluginCommandTree? Commands { get; }

    internal PluginApplicationSession(HostCommandCatalog? commands, PluginRegistration[] providers,
        RegisteredServices hostServices, IEnumerable<ServiceDescriptor> registrations, ServiceProviderOptions? options = null,
        Func<PluginRegistration, Endpoint, HostOffers, Endpoint>? connect = null)
    {
        Providers = providers;
        HostServices = hostServices;
        this.connect = connect ?? NativePluginExecutor.Connect;
        validateScopes = options?.ValidateScopes == true;
        Commands = commands == null ? null : new PluginCommandTree(commands, providers, this);

        // BuildServiceProvider snapshots descriptors. Only plugin imports need a writable copy.
        if (providers.Length == 0 && registrations is IServiceCollection services)
        {
            root = services.BuildServiceProvider(options ?? new());
            return;
        }

        IServiceCollection snapshot = new ServiceCollection();
        foreach (var descriptor in registrations) snapshot.Add(descriptor);
        foreach (var provider in providers.OrderBy(p => p.Manifest.Id, StringComparer.Ordinal))
        {
            var offers = provider.Manifest.Exports.Select(e => new Offer(e.ContractId, e.Fingerprint, e.ExportId, e.Key, e.Name, e.Lifetime));
            hostServices.AddImports(snapshot, offers, (sp, import, offer) =>
                new(Scopes.Find(sp), () => GetConnection(provider).Channel, import, offer, provider.Manifest.Id));
        }
        root = snapshot.BuildServiceProvider(options ?? new());
    }

    // Ordinary local runs own their DI scopes directly. Publish the directory only
    // after the root is attached, even if several admitted runs race to open it.
    private ScopeDirectory Scopes => scopes ?? InitializeScopes();

    private ScopeDirectory InitializeScopes()
    {
        lock (gate)
        {
            if (scopes != null) return scopes;
            var directory = new ScopeDirectory { Application = this };
            directory.AttachRoot(root);
            return scopes = directory;
        }
    }

    public static IDisposable EnterLocalCommand(IServiceProvider services) => new PluginCallChain(services);

    public PluginServiceScope CreateAsyncScope()
    {
        using var admission = EnterRun();
        return Scopes.Create();
    }

    public Run EnterRun() => EnterUse(false);

    internal PluginServiceScope? BorrowCommandScope(IServiceProvider provider) =>
        Scopes.Owns(provider) ? null : new(Scopes, provider, null, 0);

    internal Run EnterUse(bool nested)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed != null && (!nested || active == 0), this);
            active++;
            return new Run(this);
        }
    }

    public sealed class Run : IDisposable
    {
        private PluginApplicationSession? session;
        internal Run(PluginApplicationSession owner) => session = owner;
        public PluginServiceScope CreateAsyncScope() => session!.Scopes.Create();

        public Task<int> DispatchAsync(IServiceProvider services, CommandExecuteContext context,
            string[] args, CancellationToken token, Action? validateRequired) =>
            session!.Commands!.DispatchRunAsync(services, context, args, token, validateRequired);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref session, null) is not { } app) return;
            lock (app.gate)
                if (--app.active == 0) app.drained?.TrySetResult();
        }
    }

    internal Connection GetConnection(PluginRegistration plugin)
    {
        var cache = LazyInitializer.EnsureInitialized(ref connections, static () => new(StringComparer.Ordinal));
        var entry = cache.GetOrAdd(plugin.Manifest.Id, _ => new Lazy<Connection>(() => new Connection(this, plugin)));
        try { return entry.Value; }
        catch
        {
            cache.TryRemove(new KeyValuePair<string, Lazy<Connection>>(plugin.Manifest.Id, entry));
            throw;
        }
    }

    internal sealed unsafe class Connection : IDisposable
    {
        internal ServiceChannel Channel { get; }
        private readonly ScopeDirectory scopes;
        private readonly Endpoint host;
        private readonly bool hasServiceContracts;

        internal Connection(PluginApplicationSession session, PluginRegistration plugin)
        {
            hasServiceContracts = plugin.Manifest.Imports.Length != 0 || plugin.Manifest.Exports.Length != 0;
            var offers = session.HostServices.Offers(plugin.Manifest.Imports.Select(i => i.ContractId));
            scopes = session.Scopes;
            var local = new ServiceEndpoint(session.HostServices, scopes.Root, offers.Select(o => new BindRequest(o.ContractId, o.Fingerprint, o.ExportId)));
            host = offers.Length == 0 ? local.Publish() : HostCallAdmission.Publish(local);
            try { Channel = new(local, () => host, session.connect(plugin, host, new(offers, session.validateScopes))); }
            catch { Close(host); throw; }
        }

        internal int Execute(PluginCallChain chain, byte[] request, CancellationToken token)
        {
            using var sink = new PluginCallSink(token);
            var scope = chain.Scope ?? scopes.Find(chain.Services);
            using var tracking = scope.Enter(chain.Id);
            var pair = scope.Pair(Channel);
            var call = sink.CreateCall(pair.Local, chain.Id);
            using var admission = Channel.Local.EnterScope(call);
            call.Scope = pair.Remote;
            using var path = hasServiceContracts && BindingPath.IsActive ? new BindingPath.Buffer() : null;
            var frame = path?.Frame(call) ?? new ServiceCallFrame { Context = call };
            var peer = Channel.Peer;
            fixed (byte* data = request)
            {
                var bytes = new Slice { Data = data, Count = request.Length };
                int exit = 0;
                sink.ThrowIfFailed(peer.Table->Execute(peer.Connection, pair.Remote, &bytes, &frame.Context, &exit));
                return exit;
            }
        }

        private static void Close(Endpoint endpoint)
        {
            using var sink = new PluginCallSink();
            var call = sink.CreateCall();
            sink.ThrowIfFailed(endpoint.Table->Close(endpoint.Connection, &call));
        }

        public void Dispose()
        {
            try { Channel.ClosePeer(); }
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
            if (active != 0) drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = DisposeAfterRunsAsync(completion);
        return new(completion.Task);
    }

    private async Task DisposeAfterRunsAsync(TaskCompletionSource completion)
    {
        if (drained != null) await drained.Task.ConfigureAwait(false);
        List<Exception>? errors = null;
        // An admitted run can create the first scope while shutdown waits for it.
        var directory = scopes;
        if (directory != null)
        {
            foreach (var scope in directory.Children)
            {
                try { await scope.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        if (connections != null)
        {
            foreach (var entry in connections.Values)
            {
                try { if (entry.IsValueCreated) entry.Value.Dispose(); }
                catch (Exception ex) { (errors ??= []).Add(ex); }
            }
        }
        if (directory != null)
        {
            try { await directory.Root.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        try { await root.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { (errors ??= []).Add(ex); }
        if (errors == null) completion.TrySetResult();
        else completion.TrySetException(errors);
    }
}

/// <summary>The command's current DI provider and call identity flow across asynchronous continuations.</summary>
internal sealed class PluginCallChain : IDisposable
{
    private static readonly AsyncLocal<PluginCallChain?> Active = new();
    private readonly PluginCallChain? previous = Active.Value;
    private volatile bool ended;
    internal static PluginCallChain? Current => Active.Value is { ended: false } chain && chain.Incoming?.IsCleanupLog != true ? chain : null;
    internal ulong Id { get; }
    internal IServiceProvider Services { get; }
    internal PluginEndpoint.Lease? Incoming { get; }
    internal PluginServiceScope? Scope { get; }
    private readonly IDisposable? scopeAdmission;
    private readonly IDisposable? applicationAdmission;
    private readonly IDisposable? bindingPath;

    internal PluginCallChain(IServiceProvider services, PluginEndpoint.Lease? incoming = null, PluginServiceScope? scope = null,
        ulong? chain = null)
    {
        Id = incoming?.Chain ?? chain ?? PluginIds.Next();
        Services = services;
        Incoming = incoming;
        Scope = incoming?.ScopeValue as PluginServiceScope ?? scope;
        if (incoming is { IsCleanupLog: false } && Scope != null)
        {
            applicationAdmission = Scope.Directory.Application?.EnterUse(Scope.ContainsChain(Id));
            try { scopeAdmission = Scope.Enter(Id); }
            catch { applicationAdmission?.Dispose(); throw; }
        }
        if (incoming != null) bindingPath = BindingPath.Install(incoming.Bindings);
        Active.Value = this;
    }

    // Cancel enters on the requesting thread. Install only protocol state so UnsafeRegister
    // observes that thread's user ExecutionContext and Register can still restore its own.
    internal void RunInContext(Action action)
    {
        var previousChain = Active.Value;
        using var restorePath = BindingPath.Install(Incoming?.Bindings);
        Active.Value = this;
        try { action(); }
        finally { Active.Value = previousChain; }
    }

    internal void RestoreAmbient()
    {
        Active.Value = previous;
        bindingPath?.Dispose();
    }

    public void Dispose()
    {
        RestoreAmbient();
        Release();
    }

    internal void Release()
    {
        ended = true;
        scopeAdmission?.Dispose();
        applicationAdmission?.Dispose();
    }
}
