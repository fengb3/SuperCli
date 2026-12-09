using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SuperCli.Exceptions;

namespace SuperCli.Plugins.Interop;

/// <summary>Same-RID native ABI shared by generated host and plugin adapters.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class PluginAbi
{
    public const uint Version = 2;
    public const string EntryPoint = "supercli_connect_v2";
    public const int Success = 0, ProtocolError = 1, BusinessError = 2, Cancelled = 3, Closed = 4;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Header
    {
        public uint AbiVersion, ByteSize;
        public static Header For<T>() where T : unmanaged => new() { AbiVersion = Version, ByteSize = (uint)sizeof(T) };
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Slice
    {
        public byte* Data;
        public int Count;
        public byte IsNull;
        public fixed byte Reserved[3];
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Endpoint { public Header Header; public ulong Connection; public Mgmt* Table; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ConnectIn
    {
        public Header Header;
        public fixed byte ExpectedCatalogSha256[32];
        public Endpoint* Host;
        public Slice* HostOffers;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Mgmt
    {
        public Header Header;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Call*, ulong*, int> OpenScope;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Call*, int> CloseScope;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Slice*, Call*, Binding*, int> Bind;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Call*, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, ulong, Slice*, Call*, int*, int> Execute;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> Cancel;
        public delegate* unmanaged[Cdecl]<ulong, Call*, int> Close;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Binding
    {
        public Header Header;
        public ulong Instance;
        public ContractTable* Table;
        public uint TableBytes, Reserved;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct ContractTable { public Header Header; public fixed byte ContractSha256[32]; }

    [EditorBrowsable(EditorBrowsableState.Never)]
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Call
    {
        public Header Header;
        public ulong Chain, Scope, Operation, SinkId;
        public delegate* unmanaged[Cdecl]<ulong, int, Slice*, void> Deliver;
        public delegate* unmanaged[Cdecl]<ulong, int> IsCancelled;
        public uint Flags, Reserved;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed record BindRequest(string ContractId, string Fingerprint, string ExportId)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Category { get; init; }
    }
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed record Offer(string ContractId, string Fingerprint, string ExportId, string? Key, string? Name, string Lifetime);
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed record HostOffers([property: JsonRequired] Offer[] Exports, [property: JsonRequired] bool ValidateScopes);
    internal sealed record Fault(string PluginId, string ContractId, string Member, string Reason);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new PluginConfigurationException(message);
    }

    // Both sides promise readable pointers. A header is the only part accessible until its size is checked.
    internal static void CheckHeader(void* pointer, uint bytes)
    {
        var header = (Header*)pointer;
        Require(header != null && header->AbiVersion == Version && header->ByteSize >= bytes,
            "Invalid plugin ABI version or structure size.");
    }

    public static ReadOnlySpan<byte> Bytes(Slice* slice)
    {
        Require(slice != null && slice->Count >= 0 && slice->IsNull <= 1 &&
            (slice->Count == 0 ? slice->Data == null : slice->Data != null && slice->IsNull == 0) &&
            slice->Reserved[0] == 0 && slice->Reserved[1] == 0 && slice->Reserved[2] == 0, "Invalid plugin slice.");
        return new(slice->Data, slice->Count);
    }

    internal const uint CleanupLog = 4;

    public static void ValidateCall(Call* call)
    {
        CheckHeader(call, (uint)sizeof(Call));
        Require(call->Chain != 0 && call->Deliver != null && call->IsCancelled != null &&
            (call->Flags & ~(1u | BindingPath.Present | CleanupLog)) == 0 && call->Reserved == 0, "Invalid plugin call context.");
        if ((call->Flags & BindingPath.Present) != 0) CheckHeader(call, (uint)sizeof(ServiceCallFrame));
    }

    public static void ValidateEndpoint(Endpoint* endpoint)
    {
        CheckHeader(endpoint, (uint)sizeof(Endpoint));
        Require(endpoint->Connection != 0, "Invalid plugin connection.");
        var table = endpoint->Table;
        CheckHeader(table, (uint)sizeof(Mgmt));
        Require(table->OpenScope != null && table->CloseScope != null && table->Bind != null && table->Release != null &&
            table->Execute != null && table->Cancel != null && table->Close != null, "Missing plugin management slot.");
    }

    internal static void ValidateRequest(BindRequest request)
    {
        Require(!string.IsNullOrWhiteSpace(request.ContractId) && !string.IsNullOrWhiteSpace(request.ExportId),
            "Invalid plugin binding identity.");
        _ = Digest(request.Fingerprint);
    }

    private static byte[] Digest(string hex)
    {
        if (hex is not { Length: 64 } || !hex.All(char.IsAsciiHexDigit))
            throw new PluginConfigurationException("Invalid SHA-256 fingerprint.");
        return Convert.FromHexString(hex);
    }

    public static ContractTable* CreateContractTable(string fingerprint, ReadOnlySpan<nint> slots)
    {
        byte[] digest = Digest(fingerprint);
        Require(!slots.Contains(0), "Missing plugin contract slot.");
        int bytes = checked(sizeof(ContractTable) + slots.Length * sizeof(nint));
        var table = (ContractTable*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PluginAbi), bytes);
        table->Header = new Header { AbiVersion = Version, ByteSize = (uint)bytes };
        digest.CopyTo(new Span<byte>(table->ContractSha256, 32));
        slots.CopyTo(new Span<nint>(table + 1, slots.Length));
        return table;
    }

    public static void ValidateBinding(Binding* binding, string fingerprint, int slots)
    {
        CheckHeader(binding, (uint)sizeof(Binding));
        Require(binding->Instance != 0 && binding->Reserved == 0 && slots >= 0, "Invalid plugin binding.");
        ulong bytes = (ulong)sizeof(ContractTable) + (ulong)slots * (uint)sizeof(nint);
        Require(binding->TableBytes >= bytes, "Truncated plugin contract table.");
        var table = binding->Table;
        CheckHeader(table, (uint)bytes);
        Require(table->Header.ByteSize <= binding->TableBytes, "Inconsistent plugin contract table sizes.");
        Require(new ReadOnlySpan<byte>(table->ContractSha256, 32).SequenceEqual(Digest(fingerprint)),
            "Plugin contract fingerprint mismatch.");
        Require(!new ReadOnlySpan<nint>(table + 1, slots).Contains(0), "Missing plugin contract slot.");
    }

    public static Binding BindRemote(Endpoint peer, ulong owner, BindRequest request, int slots, Call* context)
    {
        ValidateEndpoint(&peer);
        ValidateCall(context);
        ValidateRequest(request);
        using var error = new PluginCallSink();
        using var path = new BindingPath.Buffer();
        var frame = path.Frame(error.ForwardCancellation(*context));
        var json = JsonSerializer.SerializeToUtf8Bytes(request, WireJson.Default.BindRequest);
        Binding binding = default;
        int status;
        fixed (byte* data = json)
        {
            var buffer = new Slice { Data = data, Count = json.Length };
            status = peer.Table->Bind(peer.Connection, owner, &buffer, &frame.Context, &binding);
        }
        try
        {
            error.ThrowIfFailed(status);
            ValidateBinding(&binding, request.Fingerprint, slots);
            return binding;
        }
        catch when (status == Success)
        {
            // A successful Bind transferred its handle even when its advertised contract is unusable.
            if (binding.Instance != 0) peer.Table->Release(peer.Connection, binding.Instance, &frame.Context);
            throw;
        }
    }

    public static int AcceptConnect(ConnectIn* input, Endpoint* output, Call* call, string pluginId, string catalogId,
        IEnumerable<string> importedContracts, Func<Endpoint, HostOffers, PluginEndpoint> create)
    {
        try
        {
            Require(output != null, "Missing plugin connection output.");
            *output = default;
            ValidateCall(call);
            CheckHeader(input, (uint)sizeof(ConnectIn));
            Require(new ReadOnlySpan<byte>(input->ExpectedCatalogSha256, 32).SequenceEqual(Digest(catalogId)),
                "Plugin catalog fingerprint mismatch.");
            ValidateEndpoint(input->Host);
            var offers = JsonSerializer.Deserialize(Bytes(input->HostOffers), WireJson.Default.HostOffers);
            Require(offers?.Exports != null, "Invalid host offers.");
            foreach (var offer in offers!.Exports)
            {
                Require(offer != null && offer.Lifetime is "singleton" or "scoped" or "transient", "Invalid host export.");
                ValidateRequest(new(offer!.ContractId, offer.Fingerprint, offer.ExportId));
            }
            var imports = importedContracts.ToHashSet(StringComparer.Ordinal);
            var matched = offers with { Exports = offers.Exports.Where(o => imports.Contains(o.ContractId)).ToArray() };
            *output = create(*input->Host, matched).Publish();
            return Success;
        }
        catch (Exception ex) { return Fail(call, ex, pluginId, "", "Connect"); }
    }

    public static Endpoint Connect(delegate* unmanaged[Cdecl]<ConnectIn*, Endpoint*, Call*, int> connect,
        Endpoint host, HostOffers offers, string catalogId)
    {
        Require(connect != null, "Missing plugin connection entry.");
        ValidateEndpoint(&host);
        using var sink = new PluginCallSink();
        var call = sink.CreateCall();
        var json = JsonSerializer.SerializeToUtf8Bytes(offers, WireJson.Default.HostOffers);
        fixed (byte* data = json)
        {
            var buffer = new Slice { Data = data, Count = json.Length };
            var input = new ConnectIn { Header = Header.For<ConnectIn>(), Host = &host, HostOffers = &buffer };
            Digest(catalogId).CopyTo(new Span<byte>(input.ExpectedCatalogSha256, 32));
            Endpoint result = default;
            int status = connect(&input, &result, &call);
            try
            {
                sink.ThrowIfFailed(status);
                ValidateEndpoint(&result);
            }
            catch when (status == Success)
            {
                // Only call a cleanup address that lies inside a v2 management table.
                if (result.Header.AbiVersion == Version && result.Header.ByteSize >= sizeof(Endpoint) &&
                    result.Connection != 0 && result.Table != null && result.Table->Header.AbiVersion == Version &&
                    result.Table->Header.ByteSize >= sizeof(Mgmt) && result.Table->Close != null)
                    result.Table->Close(result.Connection, &call);
                throw;
            }
            return result;
        }
    }

    public static int Fail(Call* call, Exception ex, string pluginId, string contractId, string member)
    {
        int status = ex switch
        {
            PluginConfigurationException or JsonException => ProtocolError,
            ObjectDisposedException => Closed,
            OperationCanceledException => Cancelled,
            _ => BusinessError
        };
        try
        {
            ValidateCall(call);
            byte[] json;
            try
            {
                string reason;
                try { reason = ex.Message; }
                catch { reason = "Could not report plugin error."; }
                json = JsonSerializer.SerializeToUtf8Bytes(new Fault(pluginId, contractId, member, reason),
                    WireJson.Default.Fault);
            }
            catch
            {
                json = """{"pluginId":"","contractId":"","member":"","reason":"Could not report plugin error."}"""u8.ToArray();
            }
            fixed (byte* data = json)
            {
                var payload = new Slice { Data = data, Count = json.Length };
                call->Deliver(call->SinkId, status, &payload);
            }
        }
        catch { /* Invalid caller contexts cannot receive diagnostics. */ }
        return status;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(PluginAbi.BindRequest))]
[JsonSerializable(typeof(PluginAbi.HostOffers))]
[JsonSerializable(typeof(PluginAbi.Fault))]
internal partial class WireJson : JsonSerializerContext;

/// <summary>Owns a synchronous caller's sink until its native slot has returned.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed unsafe class PluginCallSink : IDisposable
{
    private static readonly ConcurrentDictionary<ulong, PluginCallSink> Sinks = new();
    private readonly ulong id = PluginIds.Next();
    private readonly CancellationToken token;
    private byte[]? payload;
    private bool invalidPayload;
    internal event Action<int>? OnDelivery;
    internal TaskCompletionSource<int>? DeliveryExit { private get; init; }
    private int deliveries;
    private int deliveredStatus;
    private PluginAbi.Call upstream;
    public bool IsNull { get; private set; }
    public ReadOnlyMemory<byte> Payload => payload;
    public PluginCallSink(CancellationToken token = default)
    {
        this.token = token;
        Sinks.TryAdd(id, this);
    }
    public PluginAbi.Call CreateCall(ulong scope = 0, ulong chain = 0, ulong operation = 0) =>
        WithSink(new PluginAbi.Call { Header = PluginAbi.Header.For<PluginAbi.Call>(), Scope = scope,
            Chain = chain == 0 ? PluginIds.Next() : chain, Operation = operation, Flags = token.IsCancellationRequested ? 1u : 0 });

    internal PluginAbi.Call ForwardCancellation(PluginAbi.Call call)
    {
        upstream = call;
        return WithSink(call);
    }

    private PluginAbi.Call WithSink(PluginAbi.Call call)
    {
        call.SinkId = id;
        call.Deliver = &Deliver;
        call.IsCancelled = &IsCancelled;
        return call;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Deliver(ulong id, int status, PluginAbi.Slice* data)
    {
        try
        {
            if (!Sinks.TryGetValue(id, out var sink)) return;
            if (Interlocked.Increment(ref sink.deliveries) != 1) return;
            sink.deliveredStatus = status;
            try
            {
                sink.payload = PluginAbi.Bytes(data).ToArray();
                sink.IsNull = data->IsNull == 1;
            }
            catch { sink.invalidPayload = true; }
            try { sink.OnDelivery?.Invoke(status); }
            finally
            {
                // Hand back the result buffer and admissions after the terminal handlers return.
                sink.DeliveryExit?.TrySetResult(status);
                GC.KeepAlive(sink);
            }
        }
        catch { /* The managed caller uses the fallback diagnostic for an invalid payload. */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IsCancelled(ulong id)
    {
        try
        {
            if (!Sinks.TryGetValue(id, out var sink)) return 0;
            var upstream = sink.upstream;
            return upstream.IsCancelled != null ? upstream.IsCancelled(upstream.SinkId) : sink.token.IsCancellationRequested ? 1 : 0;
        }
        catch { return 0; }
    }

    /// <summary>Validate one synchronous slot return. Variable-length results require one copied delivery.</summary>
    public void ThrowIfFailed(int status, bool expectPayload = false)
    {
        if (status is < PluginAbi.Success or > PluginAbi.Closed || deliveries > 1 ||
            (deliveries == 1 && deliveredStatus != status))
            throw new PluginConfigurationException("Invalid plugin result status or duplicate delivery.");
        if (status == PluginAbi.Success)
        {
            if (invalidPayload || (deliveries == 1) != expectPayload)
                throw new PluginConfigurationException("Invalid plugin result payload.");
            return;
        }
        if (status == PluginAbi.Cancelled) throw new OperationCanceledException(token);
        PluginAbi.Fault? fault = null;
        if (payload != null)
        {
            try { fault = JsonSerializer.Deserialize(payload, WireJson.Default.Fault); }
            catch (JsonException) { }
        }
        throw new PluginServiceException(fault?.PluginId ?? "", fault?.ContractId ?? "", fault?.Member ?? "",
            fault?.Reason ?? "Could not report plugin error.");
    }

    public void Dispose() => Sinks.TryRemove(id, out _);
}

internal static class PluginIds
{
    private static long last;
    internal static ulong Next() => Next(ref last);

    internal static ulong Next(ref long counter)
    {
        long previous = Volatile.Read(ref counter);
        while (previous < long.MaxValue)
        {
            long value = previous + 1;
            long observed = Interlocked.CompareExchange(ref counter, value, previous);
            if (observed == previous) return (ulong)value << 1;
            previous = observed;
        }
        throw new InvalidOperationException("Plugin handle space exhausted.");
    }
}
