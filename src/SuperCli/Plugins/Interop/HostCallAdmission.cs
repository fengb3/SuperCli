using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SuperCli.Exceptions;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins.Interop;

// A host which offers reverse services appends three pointers after the seven v2
// management slots. A command-only peer continues to use the original prefix.
internal sealed unsafe class HostCallAdmission : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct Management
    {
        internal Mgmt Base;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, ulong, ulong, Call*, Ticket*, int> Enter;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, int> Leave;
        internal delegate* unmanaged[Cdecl]<ulong, ulong, Call*, ulong*, int> BeginWait;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct Ticket
    {
        internal ulong Id, Chain;
    }

    private static readonly Management* Table = CreateTable();
    private readonly Endpoint host;
    private Ticket ticket;
    internal ulong Chain => ticket.Chain;
    private HostCallAdmission(Endpoint host) => this.host = host;

    private static Management* CreateTable()
    {
        var table = (Management*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(HostCallAdmission), sizeof(Management));
        *table = new Management { Base = *PluginEndpoint.ManagementTable, Enter = &EnterNative, Leave = &LeaveNative,
            BeginWait = &BeginWaitNative };
        table->Base.Header = Header.For<Management>();
        return table;
    }

    internal static Endpoint Publish(ServiceEndpoint endpoint)
    {
        var published = endpoint.Publish();
        published.Table = &Table->Base;
        return published;
    }

    internal static void Validate(Endpoint host)
    {
        CheckHeader(host.Table, (uint)sizeof(Management));
        var table = (Management*)host.Table;
        if (table->Enter == null || table->Leave == null || table->BeginWait == null)
            throw new PluginConfigurationException("Host does not provide reverse service call admission.");
    }

    internal static HostCallAdmission Acquire(Endpoint host, ulong owner, ulong scope, ulong inherited, PluginCallSink sink)
    {
        var result = new HostCallAdmission(host);
        // This context transports errors only. It is never used to admit an invocation.
        var error = sink.CreateCall(chain: inherited == 0 ? 1UL : inherited);
        Ticket ticket = default;
        var table = (Management*)host.Table;
        int status = table->Enter(host.Connection, owner, scope, inherited, &error, &ticket);
        try
        {
            try { sink.ThrowIfFailed(status); }
            catch (PluginServiceException) when (status == Closed) { throw new ObjectDisposedException("Plugin service scope"); }
            if (ticket.Id == 0 || ticket.Chain == 0 || (inherited != 0 && ticket.Chain != inherited))
                throw new PluginConfigurationException("Invalid host call admission.");
            result.ticket = ticket;
            return result;
        }
        catch
        {
            if (status == Success && ticket.Id != 0) table->Leave(host.Connection, ticket.Id);
            throw;
        }
    }

    internal IDisposable BeginWait(BindingToken[] path)
    {
        using var error = new PluginCallSink();
        using var buffer = new BindingPath.Buffer();
        var frame = buffer.Frame(error.CreateCall(chain: Chain), path);
        ulong id = 0;
        int status = ((Management*)host.Table)->BeginWait(host.Connection, ticket.Id, &frame.Context, &id);
        error.ThrowIfFailed(status);
        if (id == 0) throw new PluginConfigurationException("Missing host binding wait ticket.");
        return new HostCallAdmission(host) { ticket = new Ticket { Id = id } };
    }

    public void Dispose()
    {
        ulong id = ticket.Id;
        ticket = default;
        if (id != 0) ((Management*)host.Table)->Leave(host.Connection, id);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int EnterNative(ulong connection, ulong owner, ulong scope, ulong inherited, Call* error, Ticket* output)
    {
        ServiceEndpoint? endpoint = null;
        try
        {
            if (output == null) throw new PluginConfigurationException("Missing host admission output.");
            *output = default;
            ValidateCall(error);
            endpoint = (ServiceEndpoint)PluginEndpoint.Find(connection);
            *output = endpoint.Admissions.Enter(endpoint, owner, scope, inherited, *error);
            return Success;
        }
        catch (Exception ex) { return Fail(error, ex, endpoint?.PluginId ?? "", "", "EnterCall"); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BeginWaitNative(ulong connection, ulong ticket, Call* call, ulong* output)
    {
        ServiceEndpoint? endpoint = null;
        try
        {
            if (output == null) throw new PluginConfigurationException("Missing host binding wait output.");
            *output = 0;
            ValidateCall(call);
            if (BindingPath.Read(call) is not { Length: >= 2 } path)
                throw new PluginConfigurationException("Missing host binding wait ancestry or target.");
            endpoint = (ServiceEndpoint)PluginEndpoint.Find(connection);
            *output = endpoint.Admissions.BeginWait(ticket, call->Chain, path);
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, endpoint?.PluginId ?? "", "", "BeginWait"); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int LeaveNative(ulong connection, ulong ticket)
    {
        try
        {
            return ((ServiceEndpoint)PluginEndpoint.Find(connection)).Admissions.Leave(ticket) ? Success : Closed;
        }
        catch { return Closed; }
    }
}

// Only live invocations are indexed. The endpoint lease keeps the connection
// findable until Leave, including while either side is closing.
internal sealed class HostAdmissionRegistry
{
    private readonly ConcurrentDictionary<ulong, Resources> active = new();

    internal HostCallAdmission.Ticket Enter(ServiceEndpoint endpoint, ulong ownerId, ulong scopeId, ulong inherited, Call call)
    {
        var resources = new Resources();
        try
        {
            call.Chain = inherited == 0 ? PluginIds.Next() : inherited;
            call.Scope = scopeId;
            var lease = endpoint.EnterHostCall(call, ownerId, inherited != 0);
            resources.Endpoint = lease;
            var scope = (PluginServiceScope)lease.ScopeValue;
            var owner = (PluginServiceScope)lease.Value;
            var app = scope.Directory.Application!;
            resources.Application = app.EnterUse(inherited != 0 && scope.ContainsChain(inherited));
            resources.Graph = app.BindingWaits;
            resources.Chain = call.Chain;
            resources.Scope = scope.Enter(call.Chain);
            if (owner != scope) resources.Owner = owner.Enter(call.Chain);
            var ticket = new HostCallAdmission.Ticket { Id = PluginIds.Next(), Chain = call.Chain };
            active[ticket.Id] = resources;
            return ticket;
        }
        catch { resources.Dispose(); throw; }
    }

    internal bool Leave(ulong id)
    {
        if (!active.TryRemove(id, out var resources)) return false;
        resources.Dispose();
        return true;
    }

    internal ulong BeginWait(ulong ticket, ulong chain, BindingToken[] path)
    {
        if (!active.TryGetValue(ticket, out var caller) || caller.Chain != chain || caller.Graph == null)
            throw new ObjectDisposedException("Host service call admission");
        var id = PluginIds.Next();
        active[id] = new Resources { Wait = caller.Graph.Enter(path) };
        return id;
    }

    private sealed class Resources : IDisposable
    {
        internal IDisposable? Application, Scope, Owner, Endpoint, Wait;
        internal BindingWaitGraph? Graph;
        internal ulong Chain;
        public void Dispose()
        {
            Wait?.Dispose();
            Endpoint?.Dispose();
            Owner?.Dispose();
            Scope?.Dispose();
            Application?.Dispose();
        }
    }
}
