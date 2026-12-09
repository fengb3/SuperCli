using System.ComponentModel;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins;

/// <summary>Lazy binding owned by one DI proxy. Generated methods enter a call before using its slot table.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginServiceBinding
{
    private readonly PluginServiceScope owner;
    private readonly Func<ServiceChannel> channel;
    private readonly PluginServiceCatalog.Import import;
    private readonly Offer offer;
    private readonly string peerName;
    private readonly object gate = new();
    private TaskCompletionSource<Binding>? pending;
    private BindingToken bindingToken;

    internal PluginServiceBinding(PluginServiceScope owner, Func<ServiceChannel> channel, PluginServiceCatalog.Import import, Offer offer, string peerName)
    {
        this.owner = owner;
        this.channel = channel;
        this.import = import;
        this.offer = offer;
        this.peerName = peerName;
    }

    private string? Category { get; init; }
    internal PluginServiceBinding ForCategory(string category) =>
        new(owner, channel, import, offer, peerName) { Category = category };

    public PluginServiceCall Enter(CancellationToken token = default) => Enter(token, retainChain: false);

    internal PluginServiceCall Enter(CancellationToken token, bool retainChain)
    {
        var current = PluginCallChain.Current;
        var active = current?.Scope;
        bool nested = current != null && (active == null ? owner.Directory.Owns(current.Services) : active.Directory == owner.Directory);
        var invocation = nested ? active ?? owner.Directory.Find(current!.Services) : owner;
        var call = new PluginServiceCall(token);
        try
        {
            ServiceChannel? link = null;
            if (Category != null && owner.Directory.Application == null)
            {
                link = channel();
                if (link.Local.CurrentCleanupChain is > 0 and var cleanup)
                {
                    // The local scope/endpoint is draining. The host keeps its root logger
                    // alive for this close, including first-time category binding in Dispose.
                    using var restore = BindingPath.Install(null);
                    call.Context = call.Sink.CreateCall(chain: cleanup);
                    call.Context.Flags |= CleanupLog;
                    call.SetBinding(GetBinding(link, call.Context, null), import.Slots);
                    call.Channel = link;
                    return call;
                }
            }
            HostCallAdmission? admission = null;
            ulong? issued = null;
            if (owner.Directory.Application is { } app) call.Lifetime = app.EnterUse(nested);
            else
            {
                ulong inherited = nested ? current!.Id : 0;
                owner.CheckOpen(inherited);
                if (invocation != owner) invocation.CheckOpen(inherited);
                link ??= channel();
                admission = HostCallAdmission.Acquire(link.Peer, owner.PeerScope, invocation.PeerScope,
                    inherited, call.Sink);
                call.Lifetime = admission;
                issued = admission.Chain;
            }
            if (!nested || retainChain)
                call.Keep(new PluginCallChain(invocation.ServiceProvider, scope: invocation, chain: nested ? current!.Id : issued));
            ulong chain = PluginCallChain.Current!.Id;
            call.Keep(owner.Enter(chain));
            if (invocation != owner) call.Keep(invocation.Enter(chain));
            if (!string.Equals(import.Metadata.Fingerprint, offer.Fingerprint, StringComparison.Ordinal))
                throw new PluginConfigurationException($"Provider '{peerName}' export '{offer.ExportId}' for contract '{offer.ContractId}' has a mismatched fingerprint.");
            link ??= channel();
            var pair = invocation.Pair(link);
            call.Context = call.Sink.CreateCall(pair.Local, chain);
            call.EndpointLease = link.Local.EnterScope(call.Context);
            call.Context.Scope = pair.Remote;
            var bound = GetBinding(link, call.Context, admission);
            call.SetBinding(bound, import.Slots);
            call.Channel = link;
            return call;
        }
        catch { call.Dispose(); throw; }
    }

    private unsafe Binding GetBinding(ServiceChannel link, Call context, HostCallAdmission? admission)
    {
        TaskCompletionSource<Binding> attempt;
        bool bind;
        BindingToken[]? waitPath = null;
        lock (gate)
        {
            bind = pending == null;
            if (bind) bindingToken = BindingToken.Create();
            attempt = pending ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!bind && !attempt.Task.IsCompleted && BindingPath.IsActive)
            {
                if (BindingPath.Contains(bindingToken))
                    throw new PluginConfigurationException($"Circular binding for '{offer.ContractId}' export '{offer.ExportId}'.");
                waitPath = BindingPath.ToWaitPath(bindingToken);
            }
        }
        if (!bind)
        {
            using var wait = waitPath == null ? null : admission != null
                ? admission.BeginWait(waitPath) : owner.Directory.Application!.BindingWaits.Enter(waitPath);
            return attempt.Task.GetAwaiter().GetResult();
        }
        try
        {
            using var path = BindingPath.Push(bindingToken);
            var pair = owner.Pair(link);
            var request = new BindRequest(import.Metadata.ContractId, import.Metadata.Fingerprint, offer.ExportId) { Category = Category };
            var result = BindRemote(link.Peer, pair.Remote, request, import.Slots, &context);
            attempt.SetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                attempt.SetException(ex);
                _ = attempt.Task.Exception;
                pending = null;
            }
            throw;
        }
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed unsafe class PluginServiceCall : IDisposable
{
    private readonly Stack<IDisposable> admissions = new();
    private Binding binding;
    private int slots;
    private BindingPath.Buffer? path;
    public Call Context;
    public ulong Instance => binding.Instance;
    public PluginCallSink Sink { get; }
    internal PluginServiceCall(CancellationToken token) => Sink = new(token);
    internal ServiceChannel Channel { get; set; } = null!;
    internal IDisposable? Lifetime { private get; set; }
    internal PluginEndpoint.Lease? EndpointLease { private get; set; }
    internal void SetBinding(Binding value, int slots) => (binding, this.slots) = (value, slots);
    internal void Keep(IDisposable admission) => admissions.Push(admission);
    public ServiceCallFrame CreateFrame() => BindingPath.IsActive
        ? (path ??= new()).Frame(Context) : new ServiceCallFrame { Context = Context };
    public nint Slot(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, slots);
        return ((nint*)(binding.Table + 1))[index];
    }
    internal void EndStart()
    {
        path?.Dispose();
        path = null;
    }

    public void Dispose()
    {
        EndStart();
        while (admissions.TryPop(out var admission)) admission.Dispose();
        // Releasing the last native lease can run CloseScope synchronously.
        // Drop our own managed scope admissions before that callback can wait for them.
        EndpointLease?.Dispose();
        Lifetime?.Dispose();
        EndpointLease = null;
        Lifetime = null;
        Sink.Dispose();
    }

    public static IDisposable EnterIncoming(PluginEndpoint.Lease lease) =>
        new PluginCallChain(((PluginServiceScope)lease.ScopeValue).ServiceProvider, lease);

    public static Slice Buffer(byte* data, byte[]? bytes) => new()
    {
        Data = bytes is { Length: > 0 } ? data : null,
        Count = bytes?.Length ?? 0, IsNull = bytes == null ? (byte)1 : (byte)0
    };

    public static void Deliver(Call* call, byte[]? bytes)
    {
        fixed (byte* data = bytes)
        {
            var slice = Buffer(data, bytes);
            call->Deliver(call->SinkId, Success, &slice);
        }
    }
}

/// <summary>Maps the caller's cancellation probe to a token until a synchronous slot returns.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginSlotCancellation : IDisposable
{
    private readonly CancellationTokenSource source = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task polling;
    public CancellationToken Token => source.Token;

    public unsafe PluginSlotCancellation(Call call)
    {
        bool Cancelled() => call.IsCancelled(call.SinkId) != 0;
        if (Cancelled()) source.Cancel();
        polling = source.IsCancellationRequested ? Task.CompletedTask : PollAsync(Cancelled);
    }

    private async Task PollAsync(Func<bool> cancelled)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                if (cancelled()) { source.Cancel(); break; }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { polling.GetAwaiter().GetResult(); }
        finally { source.Dispose(); stop.Dispose(); }
    }
}

internal class ServiceEndpoint(RegisteredServices services, PluginServiceScope root, IEnumerable<BindRequest> authorized)
    : PluginEndpoint(services.Catalog.ProviderId, root, authorized)
{
    internal override bool RequiresCategory(string exportId) =>
        services.Exports[exportId].Contract == typeof(Logging.IPluginLog);

    internal HostAdmissionRegistry Admissions { get; } = new();
    internal override Instance Bind(Lease invocation, object ownerScope, BindRequest request)
    {
        using var chain = PluginServiceCall.EnterIncoming(invocation);
        return services.Bind(((PluginServiceScope)ownerScope).ServiceProvider, request);
    }
}
