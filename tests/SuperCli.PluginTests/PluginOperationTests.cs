using Microsoft.Extensions.DependencyInjection;
using SuperCli.Exceptions;
using SuperCli.Plugins;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Assembly = System.Reflection.Assembly;
using static SuperCli.PluginTests.PluginServiceBindingTests;

namespace SuperCli.PluginTests;

public interface IAsyncProbe
{
    Task Signal();
    Task<AsyncResult> ZResult(CancellationToken token = default);
    ValueTask Fail();
    Task<string[]> Echo(string[] input, CancellationToken token);
    ValueTask<int?> Number(int? value, CancellationToken token);
}
public sealed class AsyncResult
{
    public int Value { get; init; }
    public AsyncResult(int value) { Value = value; OnRead?.Invoke(); }
    internal static Action? OnRead;
}

public interface IAsyncCallback { Task<string> Back(string input); }

public sealed class PluginOperationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private static readonly Lazy<Assembly> Host = new(() => new GeneratorFixture(["""
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli;
        using SuperCli.PluginTests;
        public static class HostSetup
        {
            public static void Configure(IServiceCollection s)
            {
                s.ImportService<IAsyncProbe>();
                s.ExportSingleton<IAsyncCallback>(_ => new PluginOperationTests.Callback());
            }
        }
        """], assemblyName: "OperationHost").Emit());
    private const string PluginSource = """
        using Microsoft.Extensions.DependencyInjection;
        using SuperCli.PluginTests;
        namespace SuperCli;
        internal static partial class PluginServices
        {
            static partial void Configure(IServiceCollection s)
            {
                s.ImportService<IAsyncCallback>();
                s.AddTransient<PluginOperationTests.Probe>();
                s.ExportSingleton<IAsyncProbe>(p => p.GetRequiredService<PluginOperationTests.Probe>());
                s.ExportScoped<IAsyncProbe>(p => p.GetRequiredService<PluginOperationTests.Probe>(), key:"scoped");
                s.ExportTransient<IAsyncProbe>(p => p.GetRequiredService<PluginOperationTests.Probe>(), key:"transient");
            }
        }
        """;
    private static readonly Lazy<Module> Provider = new(() => new Module("AsyncProvider", PluginSource, independentRuntime: true));
    private static TaskCompletionSource<AsyncResult>? pendingResult;
    private static TaskCompletionSource? hold;
    private static Action<CancellationToken>? observe;
    private static Action? disposed;

    private static Func<int?, CancellationToken, ValueTask<int?>>? number;
    private static Func<string, Task<string>>? detached;
    private static TaskCompletionSource? backHold;
    private static Func<Task>? insideResolverCallback;

    public sealed class Callback : IAsyncCallback
    {
        public async Task<string> Back(string input)
        {
            if (backHold != null) await backHold.Task.WaitAsync(Limit);
            await Task.Yield();
            if (insideResolverCallback != null) await insideResolverCallback();
            return input + "!";
        }
    }

    public sealed class Probe : IAsyncProbe, IDisposable
    {
        private readonly IAsyncCallback callback;
        public Probe(IAsyncCallback callback)
        {
            this.callback = callback;
            if (insideResolverCallback != null)
                callback.Back("bind").WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }

        public void Dispose() => disposed?.Invoke();
        public Task Signal() { detached = callback.Back; return Task.CompletedTask; }
        public Task<AsyncResult> ZResult(CancellationToken token)
        {
            observe?.Invoke(token);
            return pendingResult!.Task;
        }
        public ValueTask Fail() => throw new InvalidOperationException("provider failed");
        public ValueTask<int?> Number(int? value, CancellationToken token)
        {
            if (number != null) return number(value, token);
            token.ThrowIfCancellationRequested();
            return new(value);
        }
        public async Task<string[]> Echo(string[] input, CancellationToken token)
        {
            observe?.Invoke(token);
            await hold!.Task.WaitAsync(Limit);
            return [await callback.Back(input[0])];
        }
    }

    [Fact]
    public async Task InlineTasksAndFaultsUseTerminalDelivery()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        await probe.Signal().WaitAsync(Limit);
        Assert.Equal(17, await probe.Number(17, default));
        Assert.Null(await probe.Number(null, default));
        var error = await Assert.ThrowsAsync<PluginServiceException>(async () => await probe.Fail());
        Assert.Equal("provider failed", error.Reason);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await probe.Number(0, new(true)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("scoped")]
    [InlineData("transient")]
    public async Task PendingCallReentersClosingOwnerWithCopiedInput(string? key)
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        await using var owner = app.CreateAsyncScope();
        await using var other = app.CreateAsyncScope();
        var probe = owner.ServiceProvider.GetRequiredKeyedService<IAsyncProbe>(key);
        if (key == null) Assert.Same(probe, other.ServiceProvider.GetRequiredService<IAsyncProbe>());
        hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new CancellationTokenSource();
        int disposals = 0;
        disposed = () => Interlocked.Increment(ref disposals);
        observe = t => t.Register(() => cancelled.TrySetResult());
        try
        {
            string[] input = ["original"];
            var work = probe.Echo(input, source.Token);
            Assert.Null(PluginCallChain.Current);
            input[0] = "overwritten";
            await other.DisposeAsync().AsTask().WaitAsync(Limit);
            var closing = key == null ? app.DisposeAsync().AsTask() : owner.DisposeAsync().AsTask();
            Assert.False(closing.IsCompleted);
            Assert.Equal(0, disposals);
            source.Cancel();
            await cancelled.Task.WaitAsync(Limit);
            hold.SetResult();
            Assert.Equal(["original!"], await work.WaitAsync(Limit));
            await closing.WaitAsync(Limit);
            Assert.Equal(1, disposals);
        }
        finally { hold.TrySetResult(); observe = null; disposed = null; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AsyncResultDecodingCanReenterItsAdmittedChain(bool inherited)
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        var data = new AsyncResult(8);
        pendingResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<AsyncResult> pending;
        using (inherited ? PluginApplicationSession.EnterLocalCommand(app.Services.GetRequiredService<IServiceProvider>()) : null)
            pending = probe.ZResult();
        Assert.Null(PluginCallChain.Current);
        var close = app.DisposeAsync().AsTask();
        int observed = 0;
        AsyncResult.OnRead = () => observed = probe.Number(12, default).AsTask().GetAwaiter().GetResult()!.Value;
        try
        {
            pendingResult.SetResult(data);
            Assert.Equal(8, (await pending.WaitAsync(Limit)).Value);
            Assert.Equal(12, observed);
            await close.WaitAsync(Limit);
        }
        finally { AsyncResult.OnRead = null; }
    }

    [Fact]
    public async Task AsyncReverseCallRetainsBindingAncestryAcrossAwait()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        insideResolverCallback = probe.Signal;
        try
        {
            var error = await Assert.ThrowsAsync<PluginServiceException>(() => probe.Signal().WaitAsync(Limit));
            Assert.Contains("Circular binding", error.Reason);
        }
        finally { insideResolverCallback = null; }
    }

    [Fact]
    public async Task DetachedReverseStartHoldsItsHostTicketAfterStartReturns()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        await app.Services.GetRequiredService<IAsyncProbe>().Signal();
        backHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var work = detached!("ticket");
            var close = app.DisposeAsync().AsTask();
            Assert.False(close.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => detached!("fresh"));
            backHold.SetResult();
            Assert.Equal("ticket!", await work.WaitAsync(Limit));
            await close.WaitAsync(Limit);
        }
        finally { backHold.TrySetResult(); backHold = null; detached = null; }
    }

    [Fact]
    public async Task CancellationDuringStartReplaysAndCooperativeWorkCancels()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var source = new CancellationTokenSource();
        var stopped = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        number = (_, token) =>
        {
            token.Register(() => { Interlocked.Increment(ref count); stopped.TrySetCanceled(token); });
            started.Set();
            Assert.True(release.Wait(Limit));
            return new(stopped.Task);
        };
        try
        {
            var work = Task.Run(async () => await probe.Number(1, source.Token));
            Assert.True(started.Wait(Limit));
            source.Cancel();
            Assert.Equal(0, Volatile.Read(ref count));
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(Limit));
            Assert.Equal(1, count);
        }
        finally { release.Set(); number = null; }
    }

    [Fact]
    public async Task ReceiverCallbackExitKeepsReverseTicketAlive()
    {
        // A shared runtime here lets this test interpose on the real reverse caller's local sink.
        await using var app = Build(null, Host.Value, new Module("DeliveryExit", PluginSource));
        await app.Services.GetRequiredService<IAsyncProbe>().Signal();
        var binding = BindingOf(detached!.Target!);
        var host = (ServiceEndpoint)app.GetConnection(app.Providers.Single()).Channel.Local;
        var tickets = (System.Collections.IDictionary)typeof(HostAdmissionRegistry)
            .GetField("active", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(host.Admissions)!;
        using var recorded = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        backHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var work = PluginOperation.Invoke(binding, default, false, (call, operation) =>
            {
                operation.Sink.OnDelivery += _ =>
                {
                    recorded.Set();
                    leave.Wait(Limit);
                };
                return StartReverse(call, operation);
            }, op => System.Text.Encoding.UTF8.GetString(op.Sink.Payload.Span));
            Assert.Single(tickets);
            var close = app.DisposeAsync().AsTask();
            backHold.SetResult();
            Assert.True(recorded.Wait(Limit));
            await Assert.ThrowsAsync<TimeoutException>(() => work.WaitAsync(TimeSpan.FromMilliseconds(300)));
            Assert.Single(tickets);
            Assert.False(close.IsCompleted);
            leave.Set();
            Assert.Equal("held!", await work.WaitAsync(Limit));
            await close.WaitAsync(Limit);
            Assert.Empty(tickets);
        }
        finally { leave.Set(); backHold.TrySetResult(); backHold = null; detached = null; }
    }

    private static unsafe int StartReverse(PluginServiceCall call, PluginOperation operation)
    {
        var frame = operation.CreateFrame();
        var error = call.Context;
        var slot = (delegate* unmanaged[Cdecl]<ulong, Call*, Call*, Slice*, int>)call.Slot(0);
        var bytes = "held"u8.ToArray();
        fixed (byte* data = bytes)
        {
            var input = PluginServiceCall.Buffer(data, bytes);
            return slot(call.Instance, &frame.Context, &error, &input);
        }
    }

    [Fact]
    public async Task UnsafeCancellationCallbackReentersClosingScopeWithBindingAncestry()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        await using var owner = app.CreateAsyncScope();
        var probe = owner.ServiceProvider.GetRequiredKeyedService<IAsyncProbe>("scoped");
        await probe.Signal();
        using var source = new CancellationTokenSource();
        var marker = new AsyncLocal<string?>();
        var finish = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ancestor = BindingToken.Create();
        number = (_, token) =>
        {
            marker.Value = "registration";
            token.UnsafeRegister(_ =>
            {
                try
                {
                    Assert.Equal("cancellation thread", marker.Value);
                    Assert.Equal("cancel!", detached!("cancel").WaitAsync(Limit).GetAwaiter().GetResult());
                    finish.TrySetResult(37);
                }
                catch (Exception ex) { finish.TrySetException(ex); }
            }, null);
            return new(finish.Task);
        };
        try
        {
            Task<int?> work;
            using (BindingPath.Push(ancestor)) work = probe.Number(1, source.Token).AsTask();
            insideResolverCallback = () =>
            {
                Assert.Same(owner, PluginCallChain.Current!.Scope);
                Assert.True(BindingPath.Contains(ancestor));
                return Task.CompletedTask;
            };
            var close = app.DisposeAsync().AsTask();
            Task cancel;
            using (ExecutionContext.SuppressFlow())
                cancel = Task.Run(() => { marker.Value = "cancellation thread"; source.Cancel(); });
            await cancel.WaitAsync(Limit);
            Assert.Equal(37, await work.WaitAsync(Limit));
            await close.WaitAsync(Limit);
        }
        finally { finish.TrySetResult(0); number = null; detached = null; insideResolverCallback = null; }
    }

    [Fact]
    public async Task CallerDrainsCancellationCallbackAfterTerminalResultHasBeenDecoded()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        using var source = new CancellationTokenSource();
        using var enteredCancel = new ManualResetEventSlim();
        using var leaveCancel = new ManualResetEventSlim();
        using var decoded = new ManualResetEventSlim();
        var data = new AsyncResult(42);
        pendingResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        observe = token => token.Register(() => { enteredCancel.Set(); leaveCancel.Wait(Limit); });
        AsyncResult.OnRead = decoded.Set;
        try
        {
            var work = probe.ZResult(source.Token);
            var callback = Task.Run(() => source.Cancel());
            Assert.True(enteredCancel.Wait(Limit));
            var close = app.DisposeAsync().AsTask();
            pendingResult.SetResult(data);
            Assert.True(decoded.Wait(Limit));
            Assert.False(work.IsCompleted);
            Assert.False(close.IsCompleted);
            leaveCancel.Set();
            await callback.WaitAsync(Limit);
            Assert.Equal(42, (await work.WaitAsync(Limit)).Value);
            await close.WaitAsync(Limit);
        }
        finally { leaveCancel.Set(); pendingResult.TrySetResult(data); observe = null; AsyncResult.OnRead = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderConsumesValueTaskSourceOnce(bool fault)
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        var source = new SingleResult();
        number = (_, _) => new(source, source.Core.Version);
        try
        {
            var work = probe.Number(0, default).AsTask();
            if (fault)
            {
                source.Core.SetException(new FormatException("delayed failure"));
                var ex = await Assert.ThrowsAsync<PluginServiceException>(() => work.WaitAsync(Limit));
                Assert.Equal("delayed failure", ex.Reason);
            }
            else
            {
                source.Core.SetResult(19);
                Assert.Equal(19, await work.WaitAsync(Limit));
            }
            Assert.Equal(1, source.Reads);
        }
        finally { number = null; }
    }

    private sealed class SingleResult : IValueTaskSource<int?>
    {
        internal ManualResetValueTaskSourceCore<int?> Core = new() { RunContinuationsAsynchronously = true };
        internal int Reads;
        public int? GetResult(short token) { Interlocked.Increment(ref Reads); return Core.GetResult(token); }
        public ValueTaskSourceStatus GetStatus(short token) => Core.GetStatus(token);
        public void OnCompleted(Action<object?> callback, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => Core.OnCompleted(callback, state, token, flags);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeSlotRetainsHandleUntilCancelAndDeliverExit(bool cancelFirst)
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var probe = app.Services.GetRequiredService<IAsyncProbe>();
        var binding = BindingOf(probe);
        using var call = binding.Enter();
        var channel = call.Channel;
        var previous = channel.Local.AllocateOperationId();
        var id = channel.Local.AllocateOperationId();
        var storage = GC.AllocateArray<int>(2, pinned: true);
        using var result = new PluginCallSink();
        using var error = new PluginCallSink();
        using var enteredCancel = new ManualResetEventSlim();
        using var leaveCancel = new ManualResetEventSlim();
        using var enteredDeliver = new ManualResetEventSlim();
        using var leaveDeliver = new ManualResetEventSlim();
        var finish = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancellations = 0, completions = 0;
        result.OnDelivery += _ => { Interlocked.Increment(ref completions); enteredDeliver.Set(); leaveDeliver.Wait(Limit); };
        using var earlier = new PluginCallSink();
        Assert.Equal(Success, Start(call, previous, earlier, error, storage, valid: true));
        earlier.ThrowIfFailed(Success, expectPayload: true);
        number = (_, token) =>
        {
            token.Register(() => { Interlocked.Increment(ref cancellations); enteredCancel.Set(); leaveCancel.Wait(Limit); });
            return new(finish.Task);
        };
        try
        {
            int status = Start(call, channel.Local.AllocateOperationId(), result, error, storage, valid: false);
            Assert.NotEqual(Success, status);
            Assert.Throws<PluginServiceException>(() => error.ThrowIfFailed(status));
            Assert.Equal(0, completions);
            using var startError = new PluginCallSink();
            Assert.Equal(Success, Start(call, id, result, startError, storage, valid: true));
            Assert.Equal(Closed, Cancel(channel, previous));
            Assert.Equal(0, cancellations);
            var cancel = Task.Run(() => Cancel(channel, id));
            Assert.True(enteredCancel.Wait(Limit));
            Assert.Equal(Success, Cancel(channel, id));
            Assert.Equal(1, cancellations);
            finish.SetResult(51);
            Assert.True(enteredDeliver.Wait(Limit));
            var release = Task.Run(() => Release(channel, call.Instance));
            Assert.True(SpinWait.SpinUntil(() => ReadHandles(channel, call.Instance).Closing, Limit));
            if (cancelFirst) { leaveCancel.Set(); await cancel.WaitAsync(Limit); }
            else leaveDeliver.Set();
            Assert.False(release.IsCompleted);
            leaveCancel.Set();
            leaveDeliver.Set();
            Assert.Equal(Success, await cancel.WaitAsync(Limit));
            Assert.Equal(Success, await release.WaitAsync(Limit));
            result.ThrowIfFailed(Success, expectPayload: true);
            Assert.Equal(51, storage[0]);
            Assert.Equal(1, completions);
            Assert.Equal(Closed, Cancel(channel, id));
            int outstandingHandles = ReadHandles(channel, call.Instance).Count;
            Assert.Equal(0, outstandingHandles);
        }
        finally { leaveCancel.Set(); leaveDeliver.Set(); finish.TrySetResult(0); number = null; }
    }

    [Fact]
    public async Task ProviderOwnsVariableInputAfterNativeStartReturns()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        using var call = BindingOf(app.Services.GetRequiredService<IAsyncProbe>()).Enter();
        using var sink = new PluginCallSink();
        var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.OnDelivery += status => delivered.TrySetResult(status);
        hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            StartThenOverwriteInput(call, sink);
            hold.SetResult();
            sink.ThrowIfFailed(await delivered.Task.WaitAsync(Limit), expectPayload: true);
            Assert.Equal("[\"original!\"]", System.Text.Encoding.UTF8.GetString(sink.Payload.Span));
        }
        finally { hold.TrySetResult(); }
    }

    private static unsafe void StartThenOverwriteInput(PluginServiceCall call, PluginCallSink sink)
    {
        using var startError = new PluginCallSink();
        var error = startError.CreateCall(chain: call.Context.Chain);
        var context = sink.CreateCall(call.Context.Scope, call.Context.Chain, call.Channel.Local.AllocateOperationId());
        var slot = (delegate* unmanaged[Cdecl]<ulong, Call*, Call*, Slice*, int>)call.Slot(0);
        var bytes = "[\"original\"]"u8.ToArray();
        fixed (byte* data = bytes)
        {
            var input = PluginServiceCall.Buffer(data, bytes);
            startError.ThrowIfFailed(slot(call.Instance, &context, &error, &input));
            Array.Fill(bytes, (byte)'x');
        }
    }

    private static PluginServiceBinding BindingOf(object probe) =>
        (PluginServiceBinding)probe.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(f => f.FieldType == typeof(PluginServiceBinding)).GetValue(probe)!;

    [Fact]
    public async Task AcceptedStartDrainsTerminalEvenWithAnUnexpectedStartDiagnostic()
    {
        await using var app = Build(null, Host.Value, Provider.Value);
        var binding = BindingOf(app.Services.GetRequiredService<IAsyncProbe>());
        pendingResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var work = PluginOperation.Invoke(binding, default, false, StartWithExtraDiagnostic, _ => true);
            Assert.False(work.IsCompleted);
            pendingResult.SetResult(new AsyncResult(1));
            await Assert.ThrowsAsync<PluginConfigurationException>(() => work.WaitAsync(Limit));
        }
        finally { pendingResult.TrySetResult(new AsyncResult(2)); }
    }

    private static unsafe int StartWithExtraDiagnostic(PluginServiceCall call, PluginOperation operation)
    {
        var frame = operation.CreateFrame();
        var error = call.Context;
        var slot = (delegate* unmanaged[Cdecl]<ulong, Call*, Call*, int>)call.Slot(4);
        int status = slot(call.Instance, &frame.Context, &error);
        Fail(&error, new FormatException("unexpected start diagnostic"), "test", "contract", "start");
        return status;
    }

    // Observe the real per-connection registry in the other runtime, under its own lock.
    private static (int Count, bool Closing) ReadHandles(ServiceChannel channel, ulong instance)
    {
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(Provider.Value.Assembly)!;
        var type = context.Assemblies.Single(a => a.GetName().Name == "SuperCli").GetType(typeof(PluginEndpoint).FullName!)!;
        var endpoint = type.GetMethod("Find", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [channel.Peer.Connection]);
        lock (type.GetField("gate", hidden)!.GetValue(endpoint)!)
        {
            var instances = (System.Collections.IDictionary)type.GetField("instances", hidden)!.GetValue(endpoint)!;
            var operations = (System.Collections.IDictionary)type.GetField("operations", hidden)!.GetValue(endpoint)!;
            var node = instances[instance];
            return (instances.Count + operations.Count, node != null && (bool)node.GetType().GetField("Closing", hidden)!.GetValue(node)!);
        }
    }

    // IAsyncProbe.Number is slot 2, with a nullable Int32 argument and nullable Int32 result.
    private static unsafe int Start(PluginServiceCall call, ulong id, PluginCallSink result, PluginCallSink error, int[] storage, bool valid)
    {
        var operation = result.CreateCall(call.Context.Scope, call.Context.Chain, id);
        var rejection = error.CreateCall(chain: call.Context.Chain);
        var slot = (delegate* unmanaged[Cdecl]<ulong, Call*, Call*, byte, int, byte*, int*, int>)call.Slot(2);
        return slot(valid ? call.Instance : 0, &operation, &rejection, 1, 17,
            (byte*)Unsafe.AsPointer(ref storage[1]), (int*)Unsafe.AsPointer(ref storage[0]));
    }

    private static unsafe int Cancel(ServiceChannel channel, ulong id)
    {
        var peer = channel.Peer;
        return peer.Table->Cancel(peer.Connection, id);
    }

    private static unsafe int Release(ServiceChannel channel, ulong instance)
    {
        var peer = channel.Peer;
        using var sink = new PluginCallSink();
        var release = sink.CreateCall();
        return peer.Table->Release(peer.Connection, instance, &release);
    }
}
