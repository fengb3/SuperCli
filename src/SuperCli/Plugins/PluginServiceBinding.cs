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
    private int bindingThread;

    internal PluginServiceBinding(PluginServiceScope owner, Func<ServiceChannel> channel, PluginServiceCatalog.Import import, Offer offer, string peerName)
    {
        this.owner = owner;
        this.channel = channel;
        this.import = import;
        this.offer = offer;
        this.peerName = peerName;
    }

    public PluginServiceCall Enter(CancellationToken token = default)
    {
        var current = PluginCallChain.Current;
        var active = current?.Scope;
        bool nested = current != null && (active?.Directory == owner.Directory || owner.Directory.Owns(current.Services));
        var invocation = nested ? active ?? owner.Directory.Find(current!.Services) : owner;
        var call = new PluginServiceCall(token);
        try
        {
            if (owner.Directory.Application is { } app) call.Keep(app.EnterUse(nested));
            if (!nested) call.Keep(new PluginCallChain(invocation.ServiceProvider));
            ulong chain = PluginCallChain.Current!.Id;
            call.Keep(owner.Enter(chain));
            if (invocation != owner) call.Keep(invocation.Enter(chain));
            if (!string.Equals(import.Metadata.Fingerprint, offer.Fingerprint, StringComparison.Ordinal))
                throw new PluginConfigurationException($"Provider '{peerName}' export '{offer.ExportId}' for contract '{offer.ContractId}' has a mismatched fingerprint.");
            var link = channel();
            var pair = invocation.Pair(link);
            call.Context = call.Sink.CreateCall(pair.Local, chain);
            call.Keep(link.Local.EnterScope(call.Context));
            call.Context.Scope = pair.Remote;
            var bound = GetBinding(link, call.Context);
            call.SetBinding(bound, import.Slots);
            return call;
        }
        catch { call.Dispose(); throw; }
    }

    private unsafe Binding GetBinding(ServiceChannel link, Call context)
    {
        TaskCompletionSource<Binding> attempt;
        bool bind;
        lock (gate)
        {
            bind = pending == null;
            attempt = pending ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (bind) bindingThread = Environment.CurrentManagedThreadId;
            else if (!attempt.Task.IsCompleted && bindingThread == Environment.CurrentManagedThreadId)
                throw new PluginConfigurationException($"Circular binding for '{offer.ContractId}' export '{offer.ExportId}'.");
        }
        if (!bind) return attempt.Task.GetAwaiter().GetResult();
        try
        {
            var pair = owner.Pair(link);
            var result = BindRemote(link.Peer, pair.Remote, new(import.Metadata.ContractId, import.Metadata.Fingerprint, offer.ExportId),
                import.Slots, &context);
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
    public Call Context;
    public ulong Instance => binding.Instance;
    public PluginCallSink Sink { get; }
    internal PluginServiceCall(CancellationToken token) => Sink = new(token);
    internal void SetBinding(Binding value, int slots) => (binding, this.slots) = (value, slots);
    internal void Keep(IDisposable admission) => admissions.Push(admission);
    public nint Slot(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, slots);
        return ((nint*)(binding.Table + 1))[index];
    }
    public void Dispose()
    {
        while (admissions.TryPop(out var admission)) admission.Dispose();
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
    internal override Instance Bind(Lease invocation, object ownerScope, BindRequest request)
    {
        using var chain = PluginServiceCall.EnterIncoming(invocation);
        return services.Bind(((PluginServiceScope)ownerScope).ServiceProvider, request);
    }
}
