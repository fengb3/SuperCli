using System.ComponentModel;
using System.Runtime.InteropServices;
using SuperCli.Exceptions;
using static SuperCli.Plugins.Interop.PluginAbi;

namespace SuperCli.Plugins.Interop;

// An invocation descends from a binding attempt only while it executes under
// that resolver. Siblings in a command can therefore wait on the same binding.
[StructLayout(LayoutKind.Sequential, Pack = 8)]
internal readonly record struct BindingToken(nuint Module, ulong Sequence)
{
    internal static unsafe BindingToken Create() => new((nuint)PluginEndpoint.ManagementTable, PluginIds.Next());
}

[EditorBrowsable(EditorBrowsableState.Never)]
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct ServiceCallFrame
{
    public Call Context;
    internal BindingToken* Path;
    internal int Count;
    internal uint Reserved;
}

internal static unsafe class BindingPath
{
    internal const uint Present = 2;
    private static readonly AsyncLocal<BindingToken[]?> Active = new();
    internal static bool IsActive => Active.Value is { Length: > 0 };
    internal static bool Contains(BindingToken token) => Active.Value?.Contains(token) == true;
    internal static BindingToken[] ToWaitPath(BindingToken target) => [.. Active.Value!, target];
    internal static IDisposable Push(BindingToken token) => Install([.. Active.Value ?? [], token])!;

    internal static IDisposable? Install(BindingToken[]? value)
    {
        if (ReferenceEquals(Active.Value, value)) return null;
        var restore = new Restore(Active.Value);
        Active.Value = value;
        return restore;
    }

    private sealed class Restore(BindingToken[]? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }

    internal static BindingToken[]? Read(Call* call)
    {
        if ((call->Flags & Present) == 0) return null;
        CheckHeader(call, (uint)sizeof(ServiceCallFrame));
        var frame = (ServiceCallFrame*)call;
        if (frame->Path == null || frame->Count <= 0 || frame->Count > int.MaxValue / sizeof(BindingToken) || frame->Reserved != 0)
            throw new PluginConfigurationException("Invalid plugin binding ancestry.");
        return new ReadOnlySpan<BindingToken>(frame->Path, frame->Count).ToArray();
    }

    // Only calls inside a resolver pin an array. Each receiver copies the tokens
    // before it executes user code, so continuations cannot borrow a caller's memory.
    internal sealed class Buffer : IDisposable
    {
        private GCHandle pin;
        internal ServiceCallFrame Frame(Call call) => Frame(call, Active.Value);

        internal ServiceCallFrame Frame(Call call, BindingToken[]? path)
        {
            call.Header = Header.For<Call>();
            call.Flags &= ~Present;
            var frame = new ServiceCallFrame { Context = call };
            if (path is not { Length: > 0 }) return frame;
            if (pin.IsAllocated) throw new InvalidOperationException("A service invocation already owns its binding path.");
            pin = GCHandle.Alloc(path, GCHandleType.Pinned);
            frame.Context.Header = Header.For<ServiceCallFrame>();
            frame.Context.Flags |= Present;
            frame.Path = (BindingToken*)pin.AddrOfPinnedObject();
            frame.Count = path.Length;
            return frame;
        }
        public void Dispose() { if (pin.IsAllocated) pin.Free(); }
    }
}
