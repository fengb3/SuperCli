using System.ComponentModel;
using System.Runtime.CompilerServices;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins.Interop;

/// <summary>Caller-owned storage spanning Start, terminal delivery, and any in-flight Cancel.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginOperation
{
    private readonly PluginServiceCall call;
    private readonly CancellationToken token;
    private readonly object gate = new();
    private readonly TaskCompletionSource<int> terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ulong operation;
    private readonly ulong[]? fixedResult;
    private bool accepted, cancelSent, received;
    public PluginCallSink Sink { get; }
    public unsafe void* Output => Unsafe.AsPointer(ref fixedResult![0]);
    public unsafe byte* Presence => (byte*)Output + sizeof(ulong);

    private PluginOperation(PluginServiceCall call, CancellationToken token, bool needsOutput)
    {
        this.call = call;
        this.token = token;
        operation = call.Channel.Local.AllocateOperationId();
        if (needsOutput) fixedResult = GC.AllocateArray<ulong>(2, pinned: true);
        Sink = new(token) { DeliveryExit = terminal };
        Sink.OnDelivery += Delivered;
    }

    public ServiceCallFrame CreateFrame()
    {
        var context = Sink.CreateCall(call.Context.Scope, call.Context.Chain, operation);
        var frame = call.CreateFrame();
        context.Header = frame.Context.Header;
        context.Flags |= frame.Context.Flags & BindingPath.Present;
        frame.Context = context;
        return frame;
    }

    // A token can change before Start returns, even before the peer has installed its CTS.
    // Recheck it after acceptance. A terminal callback wins over any unsent cancellation.
    private unsafe void Cancel()
    {
        lock (gate)
        {
            if (!accepted || cancelSent || received || !token.IsCancellationRequested) return;
            cancelSent = true;
        }
        var peer = call.Channel.Peer;
        peer.Table->Cancel(peer.Connection, operation);
    }

    private void Delivered(int _)
    {
        lock (gate) received = true;
    }

    public static async Task<T> Invoke<T>(PluginServiceBinding binding, CancellationToken token, bool needsOutput,
        Func<PluginServiceCall, PluginOperation, int> start, Func<PluginOperation, T> decode)
    {
        // This async method restores its caller's ExecutionContext at the first suspension.
        // Its own chain remains valid for result DTO constructors even if the parent call exits.
        using var call = binding.Enter(token, retainChain: true);
        var operation = new PluginOperation(call, token, needsOutput);
        using var sink = operation.Sink;
        var registration = token.UnsafeRegister(static state => ((PluginOperation)state!).Cancel(), operation);
        try
        {
            int startStatus;
            try { startStatus = start(call, operation); }
            finally { call.EndStart(); }
            if (startStatus != Success) call.Sink.ThrowIfFailed(startStatus);
            lock (operation.gate) operation.accepted = true;
            operation.Cancel();
            int status = await operation.terminal.Task.ConfigureAwait(false);
            // Raw success transferred the operation, even if the peer also misused startError.
            // Validate that sink only after the peer has finished with the result buffer.
            call.Sink.ThrowIfFailed(startStatus);
            sink.ThrowIfFailed(status, expectPayload: true);
            return decode(operation);
        }
        finally
        {
            // A cancellation callback may synchronously deliver the terminal result.
            // Join it asynchronously before dropping the ticket, endpoints and result storage.
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Provider admissions, copied return address and per-invocation cancellation.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PluginIncomingOperation
{
    private readonly PluginEndpoint.Lease lease;
    private readonly PluginCallChain chain;
    private Call context;
    private readonly string contract, member;
    private readonly CancellationTokenSource? source;
    private readonly object gate = new();
    private IDisposable? registration;
    private int users = 1; // The generated Start entry itself.
    private bool terminal, cancelling;
    public string PluginId => lease.Endpoint.PluginId;
    public object Value => lease.Value;

    private PluginIncomingOperation(PluginEndpoint.Lease lease, Call context, string contract, string member, bool hasToken)
    {
        this.lease = lease;
        this.context = context;
        this.context.Header = Header.For<Call>();
        this.context.Flags &= ~BindingPath.Present;
        this.contract = contract;
        this.member = member;
        if (hasToken)
        {
            source = new();
            if ((context.Flags & 1) != 0) source.Cancel();
        }
        chain = new(((PluginServiceScope)lease.ScopeValue).ServiceProvider, lease);
    }

    public static unsafe PluginIncomingOperation Prepare(ref PluginEndpoint.Lease lease, Call* context,
        string contract, string member, bool hasToken)
    {
        var operation = new PluginIncomingOperation(lease, *context, contract, member, hasToken);
        lease = null!;
        return operation;
    }

    private void Cancel()
    {
        lock (gate)
        {
            if (source == null || terminal || cancelling) return;
            cancelling = true;
            users++;
        }
        try { chain.RunInContext(source.Cancel); }
        finally { Exit(); }
    }

    public int Start<T>(Func<CancellationToken, ValueTask<T>> invoke, Func<T, byte[]?> encode)
    {
        registration = lease.RegisterOperation(context.Operation, Cancel);
        lock (gate) users++;
        _ = CompleteAsync(invoke, encode);
        return Success;
    }

    public int Start(Func<CancellationToken, ValueTask> invoke) =>
        Start(async token => { await invoke(token).ConfigureAwait(false); return false; }, static _ => null);

    private async Task CompleteAsync<T>(Func<CancellationToken, ValueTask<T>> invoke, Func<T, byte[]?> encode)
    {
        try
        {
            var result = await invoke(source?.Token ?? default).ConfigureAwait(false);
            var bytes = encode(result);
            lock (gate) terminal = true;
            unsafe { fixed (Call* target = &context) PluginServiceCall.Deliver(target, bytes); }
        }
        catch (Exception ex)
        {
            lock (gate) terminal = true;
            unsafe { fixed (Call* target = &context) Fail(target, ex, PluginId, contract, member); }
        }
        finally { Exit(); }
    }

    public void EndStart()
    {
        chain.RestoreAmbient();
        Exit();
    }

    private void Exit()
    {
        lock (gate)
        {
            if (--users != 0) return;
            terminal = true;
        }
        registration?.Dispose();
        source?.Dispose();
        chain.Release();
        lease.Dispose();
    }
}
