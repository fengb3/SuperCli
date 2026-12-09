using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SuperCli.Exceptions;
using SuperCli.Plugins.Interop;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.PluginTests;

public sealed unsafe class PluginAbiTests
{
    [Fact]
    public void LayoutMatchesV2()
    {
        Assert.Equal(8, IntPtr.Size);
        Layout<Header>(8, ("AbiVersion", 0), ("ByteSize", 4));
        Layout<Slice>(16, ("Data", 0), ("Count", 8), ("IsNull", 12), ("Reserved", 13));
        Layout<Endpoint>(24, ("Header", 0), ("Connection", 8), ("Table", 16));
        Layout<ConnectIn>(56, ("Header", 0), ("ExpectedCatalogSha256", 8), ("Host", 40), ("HostOffers", 48));
        Layout<Mgmt>(64, ("Header", 0), ("OpenScope", 8), ("CloseScope", 16), ("Bind", 24),
            ("Release", 32), ("Execute", 40), ("Cancel", 48), ("Close", 56));
        Layout<HostCallAdmission.Management>(88, ("Base", 0), ("Enter", 64), ("Leave", 72), ("BeginWait", 80));
        Layout<HostCallAdmission.Ticket>(16, ("Id", 0), ("Chain", 8));
        Layout<Binding>(32, ("Header", 0), ("Instance", 8), ("Table", 16), ("TableBytes", 24), ("Reserved", 28));
        Layout<ContractTable>(40, ("Header", 0), ("ContractSha256", 8));
        Layout<Call>(64, ("Header", 0), ("Chain", 8), ("Scope", 16), ("Operation", 24), ("SinkId", 32),
            ("Deliver", 40), ("IsCancelled", 48), ("Flags", 56), ("Reserved", 60));
        Layout<ServiceCallFrame>(80, ("Context", 0), ("Path", 64), ("Count", 72), ("Reserved", 76));
        Assert.Equal(16, sizeof(BindingToken));
    }

    [Theory]
    [InlineData("base")]
    [InlineData("enter")]
    [InlineData("leave")]
    [InlineData("wait")]
    public void ReverseCallAdmissionRejectsIncompleteExtension(string fault)
    {
        var endpoint = new Provider().Publish();
        HostCallAdmission.Management table = default;
        table.Base = *endpoint.Table;
        table.Base.Header.ByteSize = fault == "base" ? (uint)sizeof(Mgmt) : (uint)sizeof(HostCallAdmission.Management);
        if (fault != "enter") table.Enter = (delegate* unmanaged[Cdecl]<ulong, ulong, ulong, ulong, Call*, HostCallAdmission.Ticket*, int>)1;
        if (fault != "leave") table.Leave = (delegate* unmanaged[Cdecl]<ulong, ulong, int>)1;
        if (fault != "wait") table.BeginWait = (delegate* unmanaged[Cdecl]<ulong, ulong, Call*, ulong*, int>)1;
        var candidate = endpoint;
        candidate.Table = &table.Base;
        Assert.Throws<PluginConfigurationException>(() => HostCallAdmission.Validate(candidate));
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        Assert.Equal(0, endpoint.Table->Close(endpoint.Connection, &call));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("null")]
    [InlineData("count")]
    [InlineData("reserved")]
    public void InvalidBindingAncestryIsRejectedBeforeBusinessCode(string fault)
    {
        using var sink = new PluginCallSink();
        var frame = new ServiceCallFrame { Context = sink.CreateCall(), Count = 1 };
        var token = BindingToken.Create();
        frame.Path = &token;
        frame.Context.Header = Header.For<ServiceCallFrame>();
        frame.Context.Flags |= BindingPath.Present;
        switch (fault)
        {
            case "short": frame.Context.Header = Header.For<Call>(); break;
            case "null": frame.Path = null; break;
            case "count": frame.Count = int.MaxValue; break;
            case "reserved": frame.Reserved = 1; break;
        }
        ServiceCallFrame* pointer = &frame;
        Assert.Throws<PluginConfigurationException>(() => BindingPath.Read(&pointer->Context));
        var provider = new Provider();
        var peer = provider.Publish();
        byte data = 7;
        var request = new Slice { Count = 1, Data = &data };
        int exit = 0;
        Assert.Equal(ProtocolError, peer.Table->Execute(peer.Connection, 0, &request, &frame.Context, &exit));
        Assert.Equal(0, provider.Executes);
        var close = sink.CreateCall();
        Assert.Equal(Success, peer.Table->Close(peer.Connection, &close));
    }

    private static void Layout<T>(int size, params (string Name, int Offset)[] fields) where T : unmanaged
    {
        Assert.Equal(size, sizeof(T));
        foreach (var field in fields) Assert.Equal(field.Offset, Marshal.OffsetOf<T>(field.Name).ToInt32());
    }

    [Fact]
    public void HostIssuerDoesNotWrapOrReuseIdsAfterExhaustion()
    {
        long counter = long.MaxValue - 1;
        Assert.Equal(ulong.MaxValue - 1, PluginIds.Next(ref counter));
        Assert.Throws<InvalidOperationException>(() => PluginIds.Next(ref counter));
        Assert.Throws<InvalidOperationException>(() => PluginIds.Next(ref counter));
        Assert.Equal(long.MaxValue, counter);
    }
    private static readonly string Digest = new('a', 64);
    private static readonly BindRequest Request = new("contract", Digest, "export");
    private static readonly BindRequest Other = new("other", Digest, "export");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Provider(bool host = false) : PluginEndpoint("provider", new object(), [Request])
    {
        public int Opens, Closes, Binds, Releases, Executes, Roots, Invocations;
        public Action? Running, Closing, Executing;
        public override object OpenScope(object root, ulong peerScope)
        {
            Interlocked.Increment(ref Opens);
            return new object();
        }
        public override void CloseScope(object scope) => Interlocked.Increment(ref Closes);
        public override Instance Bind(object scope, BindRequest request)
        {
            Interlocked.Increment(ref Binds);
            return new(this, host ? HostTable : PluginTable, 1);
        }
        public override void Release(object instance) => Interlocked.Increment(ref Releases);
        public override int Execute(Lease lease, ReadOnlySpan<byte> request, Call call)
        {
            Interlocked.Increment(ref Executes);
            Executing?.Invoke();
            return request[0] + 1;
        }
        public override void CloseRoot(object root)
        {
            Closing?.Invoke();
            Interlocked.Increment(ref Roots);
        }
    }

    private static readonly ContractTable* HostTable = CreateContractTable(Digest,
        [(nint)(delegate* unmanaged[Cdecl]<ulong, Call*, Slice*, int>)&HostMethod]);
    private static readonly ContractTable* PluginTable = CreateContractTable(Digest,
        [(nint)(delegate* unmanaged[Cdecl]<ulong, Call*, Slice*, int>)&PluginMethod]);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostMethod(ulong id, Call* call, Slice* input) => Invoke(id, call, input, "host");
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PluginMethod(ulong id, Call* call, Slice* input) => Invoke(id, call, input, "plugin");
    private static int Invoke(ulong id, Call* call, Slice* input, string member)
    {
        try
        {
            _ = Bytes(input);
            using var lease = PluginEndpoint.Acquire(id, Request.ContractId, call);
            var provider = (Provider)lease.Value;
            Interlocked.Increment(ref provider.Invocations);
            provider.Running?.Invoke();
            return 0;
        }
        catch (Exception ex) { return Fail(call, ex, "provider", "contract", member); }
    }

    private static int Run(Binding binding, Call call, Slice input = default) =>
        ((delegate* unmanaged[Cdecl]<ulong, Call*, Slice*, int>)((nint*)(binding.Table + 1))[0])(binding.Instance, &call, &input);

    [Fact]
    public void ManagementAndBusinessSlotsWorkInBothDirections()
    {
        foreach (var host in new[] { true, false })
        {
            var provider = new Provider(host);
            var peer = provider.Publish();
            Mgmt hostManagement = default;
            if (host)
            {
                ActualManagement = peer.Table;
                Hits = new int[7];
                hostManagement = CountedHostTable();
                peer.Table = &hostManagement;
            }
            using var sink = new PluginCallSink();
            var call = sink.CreateCall();
            ulong scope = 0;
            Assert.Equal(0, peer.Table->OpenScope(peer.Connection, 77, &call, &scope));
            Assert.NotEqual(0UL, scope);
            call.Scope = scope;
            var binding = BindRemote(peer, 0, Request, 1, &call);
            Assert.Equal(0, Run(binding, call));
            byte number = 18;
            var payload = new Slice { Data = &number, Count = 1 };
            int exit = 0;
            Assert.Equal(0, peer.Table->Execute(peer.Connection, scope, &payload, &call, &exit));
            Assert.Equal(19, exit);
            using (var lease = PluginEndpoint.Acquire(binding.Instance, "contract", &call))
            {
                Assert.Equal(77UL, lease.PeerScope);
                int cancelled = 0;
                using var operation = lease.RegisterOperation(75, () => ++cancelled);
                Assert.Equal(0, peer.Table->Cancel(peer.Connection, 75));
                Assert.Equal(1, cancelled);
            }
            Assert.Equal(4, peer.Table->Cancel(peer.Connection, 75));
            Assert.Equal(0, peer.Table->Release(peer.Connection, binding.Instance, &call));
            Assert.Equal(0, peer.Table->CloseScope(peer.Connection, scope, &call));
            call.Scope = 0;
            Assert.Equal(0, peer.Table->Close(peer.Connection, &call));
            Assert.Equal(0, peer.Table->Close(peer.Connection, &call));
            Assert.Equal((1,1,1,1,1,1,1), (provider.Opens, provider.Closes, provider.Binds,
                provider.Releases, provider.Executes, provider.Roots, provider.Invocations));
            Assert.Equal(4, Run(binding, call));
            Assert.Equal(1, provider.Invocations);
            if (host) Assert.Equal([1, 1, 1, 1, 1, 2, 2], Hits!);
        }
    }

    [Theory]
    [InlineData("version")]
    [InlineData("outer-length")]
    [InlineData("inner-length")]
    [InlineData("slot")]
    [InlineData("fingerprint")]
    [InlineData("reserved")]
    [InlineData("delivery")]
    public void BadReturnedBindingRollsBackOnce(string fault)
    {
        var provider = new Provider();
        var peer = provider.Publish();
        RealEndpoint = peer;
        var table = *peer.Table;
        table.Bind = &FaultyBind;
        peer.Table = &table;
        Fault = fault;
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        try { _ = BindRemote(peer, 0, Request, 1, &call); Assert.Fail(); }
        catch (PluginConfigurationException) { }
        Assert.Equal(1, provider.Releases);
        Assert.Equal(0, provider.Invocations);
        Assert.Equal(0, peer.Table->Close(peer.Connection, &call));
    }

    [ThreadStatic] private static string? Fault;
    [ThreadStatic] private static Endpoint RealEndpoint;
    private static readonly ContractTable* Corrupt = CreateContractTable(Digest, [(nint)1]);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FaultyBind(ulong connection, ulong scope, Slice* request, Call* call, Binding* output)
    {
        int status = RealEndpoint.Table->Bind(connection, scope, request, call, output);
        if (status != 0) return status;
        var table = output->Table;
        *Corrupt = *table;
        ((nint*)(Corrupt + 1))[0] = ((nint*)(table + 1))[0];
        output->Table = Corrupt;
        switch (Fault)
        {
            case "version": Corrupt->Header.AbiVersion = 1; break;
            case "outer-length": output->TableBytes = 39; break;
            case "inner-length": Corrupt->Header.ByteSize = 40; break;
            case "slot": ((nint*)(Corrupt + 1))[0] = 0; break;
            case "fingerprint": Corrupt->ContractSha256[0] ^= 1; break;
            case "reserved": output->Reserved = 1; break;
            case "delivery":
                Slice invalid = new() { Count = 1 };
                call->Deliver(call->SinkId, 0, &invalid);
                break;
        }
        return 0;
    }

    [Fact]
    public void BadIdentityBadSliceAndWrongConnectionCannotReachBusiness()
    {
        var a = new Provider();
        var b = new Provider();
        var left = a.Publish();
        var right = b.Publish();
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        try { _ = BindRemote(left, 0, Other, 1, &call); Assert.Fail(); }
        catch (PluginServiceException ex) { Assert.Contains("authoriz", ex.Reason); }
        Assert.Equal(0, a.Binds);
        var binding = BindRemote(left, 0, Request, 1, &call);
        Assert.Equal(4, right.Table->Release(right.Connection, binding.Instance, &call));
        foreach (var input in new[] { new Slice { Count = -1 }, new Slice { Count = 2 },
            new Slice { Count = 1, IsNull = 1 }, new Slice { IsNull = 2 }, new Slice { Data = (byte*)1 } })
            Assert.Equal(1, Run(binding, call, input));
        Assert.Equal(0, a.Invocations);
        Assert.Equal(0, left.Table->Close(left.Connection, &call));
        Assert.Equal(0, right.Table->Close(right.Connection, &call));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetirementDrainsAcceptedChainButRejectsNewWork(bool close)
    {
        var provider = new Provider();
        var peer = provider.Publish();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var sink = new PluginCallSink();
        var current = sink.CreateCall();
        var binding = BindRemote(peer, 0, Request, 1, &current);
        var accepted = current;
        provider.Running = () =>
        {
            entered.Set();
            if (!resume.Wait(Timeout)) throw new TimeoutException();
        };
        var running = Task.Run(() => Run(binding, accepted));
        Assert.True(entered.Wait(Timeout));
        provider.Running = null;
        var other = sink.CreateCall();
        // Closing from inside the admitted chain must not wait for itself.
        var status = close ? peer.Table->Close(peer.Connection, &current)
            : peer.Table->Release(peer.Connection, binding.Instance, &current);
        Assert.Equal(0, status);
        Assert.Equal(4, Run(binding, other));
        Assert.Equal(0, Run(binding, current));
        Assert.Equal(0, provider.Releases);
        resume.Set();
        Assert.Equal(0, Join(running));
        Assert.Equal(1, provider.Releases);
        Assert.Equal(4, Run(binding, current));
        Assert.Equal(0, peer.Table->Close(peer.Connection, &other));
        Assert.Equal(1, provider.Roots);
        Assert.Equal(2, provider.Invocations);
    }
    [ThreadStatic] private static Provider? Connected;
    [ThreadStatic] private static HostOffers? ReceivedOffers;
    [ThreadStatic] private static Endpoint ReceivedHost;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ConnectPeer(ConnectIn* input, Endpoint* output, Call* call) =>
        AcceptConnect(input, output, call, "plugin", Digest, [Request.ContractId], (host, offers) =>
        {
            ReceivedHost = host;
            ReceivedOffers = offers;
            return Connected = new Provider();
        });

    [Fact]
    public void HandshakeFiltersHostOffersAndAllowsRealReverseCall()
    {
        var host = new Provider(true);
        var hostEndpoint = host.Publish();
        var match = new Offer("contract", Digest, "export", null, null, "singleton");
        var ignored = match with { ContractId = "unimported", ExportId = "ignored" };
        var peer = Connect(&ConnectPeer, hostEndpoint, new([ignored, match], true), Digest);
        Assert.True(ReceivedOffers!.ValidateScopes);
        Assert.Equal([match], ReceivedOffers.Exports);
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var pluginBinding = BindRemote(peer, 0, Request, 1, &call);
        var hostBinding = BindRemote(ReceivedHost, 0, Request, 1, &call);
        var reverse = call;
        Connected!.Running = () => Assert.Equal(0, Run(hostBinding, reverse));
        Assert.Equal(0, Run(pluginBinding, call));
        Assert.Equal(1, Connected.Invocations);
        Assert.Equal(1, host.Invocations);
        Assert.Equal(0, peer.Table->Close(peer.Connection, &call));
        Assert.Equal(0, hostEndpoint.Table->Close(hostEndpoint.Connection, &call));
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("input")]
    [InlineData("header")]
    [InlineData("table-length")]
    [InlineData("slot")]
    [InlineData("offers")]
    public void ConnectionRejectionClearsOutputBeforeConstructingState(string fault)
    {
        var host = new Provider(true);
        var endpoint = host.Publish();
        var table = *endpoint.Table;
        var copy = endpoint;
        copy.Table = &table;
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var json = """{"exports": [], "validateScopes": true}"""u8;
        fixed (byte* bytes = json)
        {
            var offers = new Slice { Data = bytes, Count = json.Length };
            var input = new ConnectIn { Header = Header.For<ConnectIn>(), Host = &copy, HostOffers = &offers };
            Convert.FromHexString(Digest).CopyTo(new Span<byte>(input.ExpectedCatalogSha256, 32));
            switch (fault)
            {
                case "catalog": input.ExpectedCatalogSha256[5] ^= 127; break;
                case "input": input.Header.ByteSize = 8; break;
                case "header": copy.Header.AbiVersion = 1; break;
                case "table-length": table.Header.ByteSize = 8; break;
                case "slot": table.Cancel = null; break;
                case "offers": offers.Count = 7; break;
            }
            Endpoint result = new() { Connection = 42 };
            Connected = null;
            delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int> open = &ConnectPeer;
            Assert.Equal(1, open(&input, &result, &call));
            Assert.Equal(0UL, result.Connection);
            Assert.Null(Connected);
            Assert.Equal(0, host.Invocations);
            var ex = Assert.Throws<PluginServiceException>(() => sink.ThrowIfFailed(1));
            Assert.Equal(("plugin", "Connect"), (ex.PluginId, ex.Member));
        }
        Assert.Equal(0, endpoint.Table->Close(endpoint.Connection, &call));
    }

    [Fact]
    public void CancelPinsTheAdmittedInstanceUntilItsCallbackReturns()
    {
        var provider = new Provider();
        var endpoint = provider.Publish();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var binding = BindRemote(endpoint, 0, Request, 1, &call);
        using var lease = PluginEndpoint.Acquire(binding.Instance, Request.ContractId, &call);
        using var operation = lease.RegisterOperation(27, () =>
        {
            entered.Set();
            if (!resume.Wait(Timeout)) throw new TimeoutException();
        });
        var cancelling = Task.Run(() => endpoint.Table->Cancel(endpoint.Connection, 27));
        Assert.True(entered.Wait(Timeout));
        operation.Dispose();
        Assert.Equal(0, endpoint.Table->Release(endpoint.Connection, binding.Instance, &call));
        lease.Dispose();
        try { Assert.Equal(0, provider.Releases); }
        finally { resume.Set(); }
        Assert.Equal(0, Join(cancelling));
        Assert.Equal(1, provider.Releases);
        Assert.Equal(0, endpoint.Table->Close(endpoint.Connection, &call));
    }

    private static int Join(Task<int> work) => work.WaitAsync(Timeout).GetAwaiter().GetResult();
    [Fact]
    public void DuplicateCloseWaitsUntilRootCleanupFinishes()
    {
        var provider = new Provider();
        var peer = provider.Publish();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var duplicateStarted = new ManualResetEventSlim();
        provider.Closing = () =>
        {
            entered.Set();
            if (!resume.Wait(Timeout)) throw new TimeoutException();
        };
        var first = Task.Run(() => CloseConnection(peer));
        Assert.True(entered.Wait(Timeout));
        var second = Task.Run(() =>
        {
            duplicateStarted.Set();
            return CloseConnection(peer);
        });
        Assert.True(duplicateStarted.Wait(Timeout));
        try { Assert.False(((IAsyncResult)second).AsyncWaitHandle.WaitOne(150)); }
        finally { resume.Set(); }
        Assert.Equal(0, Join(first));
        Assert.Equal(0, Join(second));
        Assert.Equal(1, provider.Roots);
    }

    private static int CloseConnection(Endpoint peer)
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        return peer.Table->Close(peer.Connection, &call);
    }

    [Fact]
    public void FailingDiagnosticStillIdentifiesItsMember()
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        int status = Fail(&call, new BadMessage(), "p", "ctr", "M");
        var ex = Assert.Throws<PluginServiceException>(() => sink.ThrowIfFailed(status));
        Assert.Equal(("p", "ctr", "M", "Could not report plugin error."), (ex.PluginId, ex.ContractId, ex.Member, ex.Reason));
    }

    private sealed class BadMessage : Exception { public override string Message => throw new Exception(); }

    [Fact]
    public void BindForwardsTheCallersCancellationProbe()
    {
        var endpoint = new Provider().Publish();
        var copied = endpoint;
        var table = *endpoint.Table;
        table.Bind = &RequireCancelled;
        copied.Table = &table;
        using var source = new CancellationTokenSource();
        using var sink = new PluginCallSink(source.Token);
        var call = sink.CreateCall();
        source.Cancel();
        try { _ = BindRemote(copied, 0, Request, 1, &call); Assert.Fail(); }
        catch (OperationCanceledException) { }
        Assert.Equal(0, CloseConnection(endpoint));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RequireCancelled(ulong id, ulong scope, Slice* request, Call* call, Binding* output) =>
        call->IsCancelled(call->SinkId) == 1 ? 3 : 2;
    // Independent host wiring checks slot order through both tables, including the two Close and Cancel attempts.
    [ThreadStatic] private static int[]? Hits;
    [ThreadStatic] private static Mgmt* ActualManagement;
    private static Mgmt CountedHostTable() => new() { Header = Header.For<Mgmt>(), OpenScope = &OpenCounted,
        CloseScope = &CloseScopeCounted, Bind = &BindCounted, Release = &ReleaseCounted, Execute = &ExecuteCounted,
        Cancel = &CancelCounted, Close = &CloseCounted };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenCounted(ulong c, ulong s, Call* call, ulong* output)
    { ++Hits![0]; return ActualManagement->OpenScope(c, s, call, output); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CloseScopeCounted(ulong c, ulong s, Call* call)
    { ++Hits![1]; return ActualManagement->CloseScope(c, s, call); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BindCounted(ulong c, ulong s, Slice* request, Call* call, Binding* output)
    { ++Hits![2]; return ActualManagement->Bind(c, s, request, call, output); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseCounted(ulong c, ulong i, Call* call)
    { ++Hits![3]; return ActualManagement->Release(c, i, call); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ExecuteCounted(ulong c, ulong s, Slice* request, Call* call, int* exit)
    { ++Hits![4]; return ActualManagement->Execute(c, s, request, call, exit); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelCounted(ulong c, ulong o)
    { ++Hits![5]; return ActualManagement->Cancel(c, o); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CloseCounted(ulong c, Call* call)
    { ++Hits![6]; return ActualManagement->Close(c, call); }

    [Theory]
    [InlineData("table")]
    [InlineData("delivery")]
    public void BadReturnedConnectionClosesTheTransferredHandle(string fault)
    {
        var host = new Provider(true);
        var peer = host.Publish();
        Fault = fault;
        Assert.Throws<PluginConfigurationException>(() => Connect(&BadConnect, peer, new([], false), Digest));
        Assert.Equal(1, Connected!.Roots);
        Assert.Equal(0, CloseConnection(peer));
    }

    private static readonly Mgmt* Incomplete = (Mgmt*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginAbiTests), sizeof(Mgmt));
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BadConnect(ConnectIn* input, Endpoint* output, Call* call)
    {
        delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int> connect = &ConnectPeer;
        int status = connect(input, output, call);
        if (status == 0)
        {
            if (Fault == "delivery")
            {
                Slice invalid = new() { Count = 1 };
                call->Deliver(call->SinkId, 0, &invalid);
            }
            else
            {
                *Incomplete = *output->Table;
                Incomplete->Bind = null;
                output->Table = Incomplete;
            }
        }
        return status;
    }
    [Fact]
    public void ExecuteErrorDeliveryRemainsInsideTheAcceptedChain()
    {
        var provider = new Provider { Executing = () => throw new InvalidOperationException("failed command") };
        var peer = provider.Publish();
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var binding = BindRemote(peer, 0, Request, 1, &call);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var executionCall = call;
        var running = Task.Run(() =>
        {
            BlockingDelivery = () => { entered.Set(); resume.Wait(Timeout); };
            var local = executionCall;
            local.Deliver = &BlockDelivery;
            int exit = 0;
            Slice empty = default;
            return peer.Table->Execute(peer.Connection, 0, &empty, &local, &exit);
        });
        Assert.True(entered.Wait(Timeout));
        try
        {
            Assert.Equal(0, peer.Table->Close(peer.Connection, &call));
            Assert.Equal(0, provider.Roots);
            Assert.Equal(0, Run(binding, call));
        }
        finally { resume.Set(); }
        Assert.Equal(2, Join(running));
        Assert.Equal(1, provider.Roots);
    }

    [ThreadStatic] private static Action? BlockingDelivery;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BlockDelivery(ulong sinkId, int status, Slice* payload) => BlockingDelivery!();

    [Fact]
    public void InvalidDeliveredSliceCannotBecomeASuccessfulEmptyResult()
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var malformed = new Slice { Count = 2 };
        call.Deliver(call.SinkId, 0, &malformed);
        Assert.Throws<PluginConfigurationException>(() => sink.ThrowIfFailed(0));
    }
    [Fact]
    public void PeerScopeHasOneLocalPartnerPerConnection()
    {
        var a = new Provider();
        var b = new Provider();
        var left = a.Publish();
        var right = b.Publish();
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        ulong first = 0, second = 0, rejected = 99;
        Assert.Equal(0, left.Table->OpenScope(left.Connection, 9, &call, &first));
        Assert.Equal(0, right.Table->OpenScope(right.Connection, 9, &call, &second));
        Assert.Equal(1, left.Table->OpenScope(left.Connection, 9, &call, &rejected));
        Assert.Equal(0UL, rejected);
        Assert.Equal(1, a.Opens);
        Assert.Equal(4, right.Table->CloseScope(right.Connection, first, &call));
        Assert.Equal(0, CloseConnection(left));
        Assert.Equal(0, CloseConnection(right));
        Assert.Equal((1, 1), (a.Closes, b.Closes));
    }

    [Theory]
    [InlineData(2, 0, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(0, 0, 2)]
    [InlineData(3, 3, 2)]
    [InlineData(0, 0, 1)]
    public void FixedResultRejectsUnexpectedStatusOrDelivery(int delivered, int returned, int count)
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        Slice empty = default;
        for (var i = 0; i < count; ++i) call.Deliver(call.SinkId, delivered, &empty);
        Assert.Throws<PluginConfigurationException>(() => sink.ThrowIfFailed(returned));
    }

    [Fact]
    public void VariableResultRequiresExactlyOneMatchingCopiedDelivery()
    {
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        Assert.Throws<PluginConfigurationException>(() => sink.ThrowIfFailed(0, expectPayload: true));
        byte value = 17;
        var bytes = new Slice { Data = &value, Count = 1 };
        call.Deliver(call.SinkId, 0, &bytes);
        value = 91;
        sink.ThrowIfFailed(0, expectPayload: true);
        Assert.Equal(new byte[] { 17 }, sink.Payload.ToArray());
        call.Deliver(call.SinkId, 0, &bytes);
        Assert.Throws<PluginConfigurationException>(() => sink.ThrowIfFailed(0, expectPayload: true));
        Assert.Equal(new byte[] { 17 }, sink.Payload.ToArray());
    }

    [Fact]
    public void OutOfOrderStartsAndSkippedIdsCannotRedirectLateCancel()
    {
        var a = new Provider();
        var b = new Provider();
        var peer = a.Publish();
        var other = b.Publish();
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var binding = BindRemote(peer, 0, Request, 1, &call);
        using (var lease = PluginEndpoint.Acquire(binding.Instance, Request.ContractId, &call))
        {
            // Each connection's sender burns an ID even if it never sends that Start.
            ulong earlier = b.AllocateOperationId();
            Assert.Equal(earlier, a.AllocateOperationId());
            // With only one active registration, no single registration should grow a table of historical IDs.
            long largestRegistration = 0;
            for (int i = 0; i < 4096; ++i)
            {
                _ = b.AllocateOperationId();
                var id = b.AllocateOperationId();
                long before = GC.GetAllocatedBytesForCurrentThread();
                using (lease.RegisterOperation(id, static () => { })) { }
                largestRegistration = Math.Max(largestRegistration, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.InRange(largestRegistration, 0, 16 * 1024);
            ulong later = b.AllocateOperationId();
            Assert.Equal(earlier + 8193UL, later);
            int earlierCancels = 0, laterCancels = 0;
            using var active = lease.RegisterOperation(later, () => laterCancels++);
            using (var delayed = lease.RegisterOperation(earlier, () => earlierCancels++))
            {
                Assert.Throws<PluginConfigurationException>(() => lease.RegisterOperation(earlier, () => { }));
                Assert.Equal(0, peer.Table->Cancel(peer.Connection, earlier));
            }
            Assert.Equal(4, peer.Table->Cancel(peer.Connection, earlier));
            Assert.Equal(4, other.Table->Cancel(other.Connection, later));
            Assert.Equal(0, peer.Table->Cancel(peer.Connection, later));
            Assert.Equal((1, 1), (earlierCancels, laterCancels));
        }
        Assert.Equal(0, CloseConnection(peer));
        Assert.Equal(0, CloseConnection(other));
    }
}
