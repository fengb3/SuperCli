using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SuperCli.Exceptions;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins.Interop;

/// <summary>Connection-local dispatch and ownership shared by the two sides of the ABI.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract unsafe class PluginEndpoint
{
    private static readonly ConcurrentDictionary<ulong, PluginEndpoint> Connections = new();
    private static readonly ConcurrentDictionary<ulong, PluginEndpoint> InstanceOwners = new();
    private static long connectionSequence;
    private static readonly Mgmt* Management = CreateManagement();
    internal static Mgmt* ManagementTable => Management;

    private readonly object gate = new();
    private readonly AsyncLocal<Node?> currentCleanup = new();
    private readonly HashSet<ulong> cleanupLogChains = [];
    private readonly Node root;
    internal ulong CurrentCleanupChain => currentCleanup.Value is { } node && !node.Drained.Task.IsCompleted
        ? node.CleanupChain : 0;
    internal void AllowCleanupLogs(ulong chain) { lock (gate) cleanupLogChains.Add(chain); }
    internal void RevokeCleanupLogs(ulong chain) { lock (gate) cleanupLogChains.Remove(chain); }
    private readonly Dictionary<ulong, Node> scopes = [];
    private readonly Dictionary<ulong, ulong> peerScopes = [];
    private readonly Dictionary<ulong, Node> instances = [];
    private readonly Dictionary<ulong, Operation> operations = [];
    private ulong lastOutgoingOperation;
    private readonly Dictionary<string, BindRequest> authorized;
    private readonly Dictionary<ulong, ulong> chainScopes = [];
    private ulong connection;

    public string PluginId { get; }

    protected PluginEndpoint(string pluginId, object root, IEnumerable<BindRequest> authorizedExports)
    {
        PluginId = pluginId;
        this.root = new Node(0, root, null, NodeKind.Root);
        authorized = authorizedExports.ToDictionary(x => x.ExportId, StringComparer.Ordinal);
        foreach (var request in authorized.Values) ValidateRequest(request);
    }

    /// <summary>Mint an outgoing Start ID on this endpoint's paired connection. A failed or skipped Start burns its ID.</summary>
    public ulong AllocateOperationId()
    {
        lock (gate)
        {
            if (root.Disposing) throw ClosedHandle();
            return checked(++lastOutgoingOperation);
        }
    }

    public Endpoint Publish()
    {
        lock (gate)
        {
            if (root.Closing) throw ClosedHandle();
            if (connection == 0)
            {
                var next = Interlocked.Increment(ref connectionSequence);
                if (next <= 0 || next > long.MaxValue / 2) throw new InvalidOperationException("Plugin connection space exhausted.");
                // Odd IDs distinguish connections even after their live registry entry is removed.
                connection = ((ulong)next << 1) | 1;
                Connections.TryAdd(connection, this);
            }
            return new Endpoint { Header = Header.For<Endpoint>(), Connection = connection, Table = Management };
        }
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class Instance(object value, ContractTable* table, int slots)
    {
        public object Value { get; } = value;
        public ContractTable* Table { get; } = table;
        public int Slots { get; } = slots;
    }

    public virtual object OpenScope(object root, ulong peerScope) => root;
    public virtual void CloseScope(object scope) { }
    internal virtual bool RequiresCategory(string exportId) => false;
    public virtual Instance Bind(object ownerScope, BindRequest request) => throw new PluginConfigurationException("Unknown plugin export.");
    internal virtual Instance Bind(Lease invocation, object ownerScope, BindRequest request) => Bind(ownerScope, request);
    public virtual void Release(object instance) { }
    public virtual int Execute(Lease lease, ReadOnlySpan<byte> request, Call call) => throw new PluginConfigurationException("Unknown plugin command.");
    public virtual void CloseRoot(object root) { }

    internal enum NodeKind { Root, Scope, Instance }
    internal sealed class Node(ulong id, object value, Node? parent, NodeKind kind)
    {
        internal readonly ulong Id = id;
        internal readonly object Value = value;
        internal readonly Node? Parent = parent;
        internal readonly NodeKind Kind = kind;
        internal readonly Dictionary<ulong, int> Chains = [];
        internal readonly HashSet<Node> Children = [];
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Contract;
        internal ulong PeerScope, CleanupChain;
        internal bool IsLogger;
        internal bool Closing, Disposing;
        internal Exception? CleanupFailure;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class Lease : IDisposable
    {
        private readonly PluginEndpoint owner;
        internal readonly Node[] Nodes;
        internal bool Released;
        internal bool IsCleanupLog;
        internal HashSet<ulong>? Operations;
        internal BindingToken[]? Bindings;
        public ulong Chain { get; }
        public ulong Scope { get; }
        public ulong PeerScope { get; }
        public object ScopeValue { get; }
        public object Value { get; }
        public PluginEndpoint Endpoint => owner;

        internal Lease(PluginEndpoint owner, ulong chain, Node scope, Node value, Node[] nodes)
        {
            this.owner = owner;
            Chain = chain;
            Scope = scope.Id;
            ScopeValue = scope.Value;
            PeerScope = scope.PeerScope;
            Value = value.Value;
            Nodes = nodes;
        }

        /// <summary>Register the peer's active Start. The peer issues each ID once, and Starts can arrive out of order.</summary>
        public IDisposable RegisterOperation(ulong operation, Action cancel)
        {
            ArgumentNullException.ThrowIfNull(cancel);
            lock (owner.gate)
            {
                if (Released) throw ClosedHandle();
                if (operation == 0 || owner.operations.ContainsKey(operation))
                    throw new PluginConfigurationException("Invalid or already active plugin operation ID.");
                var registration = new Operation(owner, this, operation, cancel);
                owner.operations.Add(operation, registration);
                (Operations ??= []).Add(operation);
                return registration;
            }
        }

        public void Dispose() => owner.Leave(this);
    }

    private sealed class Operation(PluginEndpoint owner, Lease lease, ulong id, Action cancel) : IDisposable
    {
        internal readonly Action Cancel = cancel;
        internal readonly Lease Lease = lease;

        public void Dispose()
        {
            lock (owner.gate)
            {
                owner.operations.Remove(id);
                Lease.Operations?.Remove(id);
            }
        }
    }

    private static ObjectDisposedException ClosedHandle() => new("Plugin handle");
    internal static PluginEndpoint Find(ulong id) => Connections.TryGetValue(id, out var value) ? value : throw ClosedHandle();
    private Node Scope(ulong id) => id == 0 ? root : scopes.TryGetValue(id, out var scope) ? scope : throw ClosedHandle();
    private Node Bound(ulong id) => instances.TryGetValue(id, out var value) ? value : throw ClosedHandle();

    /// <summary>Use before touching a provider instance from a generated business slot. Keep until completion.</summary>
    public static Lease Acquire(ulong instance, string contractId, Call* call)
    {
        ValidateCall(call);
        var path = BindingPath.Read(call);
        if (!InstanceOwners.TryGetValue(instance, out var owner)) throw ClosedHandle();
        lock (owner.gate)
        {
            var node = owner.Bound(instance);
            if (node.Contract != contractId) throw new PluginConfigurationException("Plugin instance contract mismatch.");
            var lease = owner.Enter(*call, node, node.IsLogger);
            lease.Bindings = path;
            return lease;
        }
    }

    // The initiating side owns an existing DI scope. Reserve its handle before asking
    // the peer to open its counterpart, then attach the returned peer handle.
    internal ulong ReserveScope(object state)
    {
        lock (gate)
        {
            if (root.Closing) throw ClosedHandle();
            var node = new Node(PluginIds.Next(), state, root, NodeKind.Scope);
            scopes.Add(node.Id, node);
            root.Children.Add(node);
            return node.Id;
        }
    }

    internal void PairScope(ulong local, ulong peer)
    {
        lock (gate)
        {
            var node = Scope(local);
            if (peer == 0 || node.PeerScope != 0 || !peerScopes.TryAdd(peer, local))
                throw new PluginConfigurationException("Invalid or already paired peer scope.");
            node.PeerScope = peer;
        }
    }

    internal ulong FindPeerScope(ulong peer)
    {
        lock (gate) return peerScopes.TryGetValue(peer, out var local) && local != 0 ? local : throw ClosedHandle();
    }

    internal Lease EnterScope(Call call)
    {
        lock (gate) return Enter(call, Scope(call.Scope));
    }

    internal Lease EnterHostCall(Call call, ulong owner, bool inherited)
    {
        lock (gate)
        {
            // A reverse call can only inherit an ID previously admitted on this connection.
            if (inherited && !chainScopes.ContainsKey(call.Chain)) throw ClosedHandle();
            return Enter(call, Scope(owner));
        }
    }

    // Must hold gate. A lease covers both the binding owner's scope and the invocation scope.
    private Lease Enter(Call call, Node value, bool logger = false)
    {
        var scope = Scope(call.Scope);
        bool cleanupLog = (call.Flags & CleanupLog) != 0;
        if (cleanupLog != cleanupLogChains.Contains(call.Chain) || (cleanupLog && (!logger || scope != root)))
            throw ClosedHandle();
        if (chainScopes.TryGetValue(call.Chain, out ulong existing) && existing != scope.Id)
            throw new PluginConfigurationException("Plugin call chain scope mismatch.");
        Node[] nodes = new[] { root, scope, value.Parent ?? root, value }.Distinct().ToArray();
        foreach (var node in nodes)
            if (node.Disposing || (node.Closing && !node.Chains.ContainsKey(call.Chain))) throw ClosedHandle();
        foreach (var node in nodes) node.Chains[call.Chain] = node.Chains.GetValueOrDefault(call.Chain) + 1;
        chainScopes[call.Chain] = scope.Id;
        return new Lease(this, call.Chain, scope, value, nodes) { IsCleanupLog = cleanupLog };
    }

    private void Leave(Lease lease)
    {
        List<Node> ready = [];
        lock (gate)
        {
            if (lease.Released) return;
            lease.Released = true;
            if (lease.Operations != null)
                foreach (ulong id in lease.Operations) operations.Remove(id);
            foreach (var node in lease.Nodes)
            {
                if (--node.Chains[lease.Chain] == 0) node.Chains.Remove(lease.Chain);
                Collect(node, ready);
            }
            if (!root.Chains.ContainsKey(lease.Chain)) chainScopes.Remove(lease.Chain);
        }
        Clean(ready);
    }

    // A closing parent keeps all children available to chains already executing through it.
    private static void Collect(Node node, List<Node> ready)
    {
        if (!node.Closing || node.Disposing || node.Chains.Count != 0) return;
        if (node.Children.Count == 0)
        {
            node.Disposing = true;
            ready.Add(node);
            return;
        }
        foreach (var child in node.Children)
        {
            if (!child.Closing) child.CleanupChain = node.CleanupChain;
            child.Closing = true;
            Collect(child, ready);
        }
    }

    private void Clean(List<Node> ready)
    {
        for (int i = 0; i < ready.Count; ++i)
        {
            var node = ready[i];
            var previous = currentCleanup.Value;
            currentCleanup.Value = node;
            Exception? failure = node.CleanupFailure;
            try
            {
                switch (node.Kind)
                {
                    case NodeKind.Instance: Release(node.Value); break;
                    case NodeKind.Scope: CloseScope(node.Value); break;
                    case NodeKind.Root: CloseRoot(node.Value); break;
                }
            }
            catch (Exception ex) { failure ??= ex; }
            finally { currentCleanup.Value = previous; }
            lock (gate)
            {
                switch (node.Kind)
                {
                    case NodeKind.Instance:
                        InstanceOwners.TryRemove(node.Id, out _);
                        instances.Remove(node.Id);
                        break;
                    case NodeKind.Scope:
                        scopes.Remove(node.Id);
                        peerScopes.Remove(node.PeerScope);
                        break;
                    case NodeKind.Root:
                        Connections.TryRemove(connection, out _);
                        operations.Clear();
                        break;
                }
                if (node.Parent is { } parent)
                {
                    parent.Children.Remove(node);
                    parent.CleanupFailure ??= failure;
                    Collect(parent, ready);
                }
                if (failure == null) node.Drained.TrySetResult();
                else node.Drained.TrySetException(failure);
            }
        }
    }

    private void Retire(Node node, ulong callerChain)
    {
        List<Node> ready = [];
        bool wait;
        lock (gate)
        {
            if (!node.Closing) node.CleanupChain = callerChain;
            node.Closing = true;
            // A disposer can reenter Close on a parent that is waiting for this very disposer.
            bool inCleanup = currentCleanup.Value is { } current && !current.Drained.Task.IsCompleted;
            wait = !node.Chains.ContainsKey(callerChain) && !inCleanup;
            Collect(node, ready);
        }
        Clean(ready);
        if (wait) node.Drained.Task.GetAwaiter().GetResult();
    }

    private static Mgmt* CreateManagement()
    {
        var table = (Mgmt*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginEndpoint), sizeof(Mgmt));
        *table = new Mgmt { Header = Header.For<Mgmt>(), OpenScope = &OpenNative, CloseScope = &CloseScopeNative,
            Bind = &BindNative, Release = &ReleaseNative, Execute = &ExecuteNative, Cancel = &CancelNative, Close = &CloseNative };
        return table;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OpenNative(ulong id, ulong peer, Call* call, ulong* output)
    {
        PluginEndpoint? owner = null;
        Lease? lease = null;
        try
        {
            if (output == null) throw new PluginConfigurationException("Missing plugin scope output.");
            *output = 0;
            ValidateCall(call);
            owner = Find(id);
            lock (owner.gate)
            {
                lease = owner.Enter(*call, owner.root);
                if (peer == 0 || !owner.peerScopes.TryAdd(peer, 0))
                    throw new PluginConfigurationException("Invalid or already paired peer scope.");
            }
            object state;
            try { state = owner.OpenScope(owner.root.Value, peer); }
            catch
            {
                lock (owner.gate) owner.peerScopes.Remove(peer);
                throw;
            }
            lock (owner.gate)
            {
                var node = new Node(PluginIds.Next(), state, owner.root, NodeKind.Scope) { PeerScope = peer };
                owner.scopes.Add(node.Id, node);
                owner.peerScopes[peer] = node.Id;
                owner.root.Children.Add(node);
                *output = node.Id;
            }
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", "", "OpenScope"); }
        finally { lease?.Dispose(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CloseScopeNative(ulong id, ulong scope, Call* call)
    {
        PluginEndpoint? owner = null;
        try
        {
            ValidateCall(call);
            owner = Find(id);
            if (scope == 0) throw new PluginConfigurationException("Root scope requires connection close.");
            Node node;
            lock (owner.gate) node = owner.Scope(scope);
            owner.Retire(node, call->Chain);
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", "", "CloseScope"); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BindNative(ulong id, ulong scope, Slice* request, Call* call, Binding* output)
    {
        PluginEndpoint? owner = null;
        Lease? lease = null;
        BindRequest? parsed = null;
        try
        {
            if (output == null) throw new PluginConfigurationException("Missing plugin binding output.");
            *output = default;
            ValidateCall(call);
            owner = Find(id);
            parsed = JsonSerializer.Deserialize(Bytes(request), WireJson.Default.BindRequest);
            if (parsed == null) throw new PluginConfigurationException("Invalid plugin bind request.");
            if (!owner.authorized.TryGetValue(parsed.ExportId ?? "", out var allowed) ||
                allowed.ContractId != parsed.ContractId || allowed.Fingerprint != parsed.Fingerprint)
                throw new PluginConfigurationException("Plugin export is not authorized or has a mismatched fingerprint.");
            if (owner.RequiresCategory(allowed.ExportId) != (parsed.Category != null))
                throw new PluginConfigurationException("Only the built-in logging export requires a binding category.");
            Node parent;
            var path = BindingPath.Read(call);
            lock (owner.gate)
            {
                parent = owner.Scope(scope);
                lease = owner.Enter(*call, parent, parsed.Category != null && parent == owner.root);
                lease.Bindings = path;
            }
            var instance = owner.Bind(lease, parent.Value, parsed);
            try
            {
                var result = new Binding { Header = Header.For<Binding>(), Instance = PluginIds.Next(), Table = instance.Table };
                CheckHeader(instance.Table, (uint)sizeof(ContractTable));
                result.TableBytes = instance.Table->Header.ByteSize;
                ValidateBinding(&result, allowed.Fingerprint, instance.Slots);
                lock (owner.gate)
                {
                    var node = new Node(result.Instance, instance.Value, parent, NodeKind.Instance)
                    {
                        Contract = parsed.ContractId, IsLogger = parsed.Category != null && parent == owner.root
                    };
                    owner.instances.Add(node.Id, node);
                    parent.Children.Add(node);
                    InstanceOwners.TryAdd(node.Id, owner);
                    *output = result;
                }
            }
            catch { owner.Release(instance.Value); throw; }
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", parsed?.ContractId ?? "", "Bind"); }
        finally { lease?.Dispose(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseNative(ulong id, ulong instance, Call* call)
    {
        PluginEndpoint? owner = null;
        try
        {
            ValidateCall(call);
            owner = Find(id);
            Node node;
            lock (owner.gate) node = owner.Bound(instance);
            owner.Retire(node, call->Chain);
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", "", "Release"); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ExecuteNative(ulong id, ulong scope, Slice* request, Call* call, int* exitCode)
    {
        PluginEndpoint? owner = null;
        Lease? lease = null;
        try
        {
            ValidateCall(call);
            if (exitCode == null || scope != call->Scope) throw new PluginConfigurationException("Invalid plugin Execute arguments.");
            owner = Find(id);
            var bytes = Bytes(request);
            var path = BindingPath.Read(call);
            lock (owner.gate) lease = owner.Enter(*call, owner.Scope(scope));
            lease.Bindings = path;
            // Execute receives a by-value Call prefix. The lease owns the copied extension.
            var context = *call;
            context.Header = Header.For<Call>();
            context.Flags &= ~BindingPath.Present;
            *exitCode = owner.Execute(lease, bytes, context);
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", "", "Execute"); }
        finally { lease?.Dispose(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelNative(ulong id, ulong operation)
    {
        try
        {
            var owner = Find(id);
            Lease pin;
            Operation entry;
            lock (owner.gate)
            {
                if (!owner.operations.TryGetValue(operation, out entry!)) return Closed;
                var lease = entry.Lease;
                var call = new Call { Chain = lease.Chain, Scope = lease.Scope };
                pin = owner.Enter(call, lease.Nodes[^1]);
            }
            using (pin) entry.Cancel();
            return Success;
        }
        catch (ObjectDisposedException) { return Closed; }
        catch { return BusinessError; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CloseNative(ulong id, Call* call)
    {
        PluginEndpoint? owner = null;
        try
        {
            ValidateCall(call);
            if (Connections.TryGetValue(id, out owner)) owner.Retire(owner.root, call->Chain);
            else if (id < 3 || (id & 1) == 0 || id >> 1 > (ulong)Volatile.Read(ref connectionSequence)) throw ClosedHandle();
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, owner?.PluginId ?? "", "", "Close"); }
    }
}
