using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace SuperCli.Plugins.Logging;

// Public so each independently compiled consumer can generate a strongly typed v2 adapter.
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IPluginLog
{
    bool IsEnabled(LogLevel level);
    void Log(PluginLogEvent entry);
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record PluginLogEvent(LogLevel Level, int EventNumber, string? EventName, string Message,
    PluginLogField[] Fields, PluginLogError? Error, PluginLogScope[] Scopes);

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record PluginLogScope(PluginLogField Value, PluginLogField[]? Fields);

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record PluginLogError(string TypeName, string Message, string? StackTrace);

/// <summary>The original plugin exception information supplied to a host log provider.</summary>
public sealed class PluginLogException(string originalType, string message, string? originalStackTrace) : Exception(message)
{
    public string OriginalType { get; } = originalType;
    public override string? StackTrace => originalStackTrace;
    public override string ToString() => $"{OriginalType}: {Message}" +
        (StackTrace == null ? "" : Environment.NewLine + StackTrace);
}

[EditorBrowsable(EditorBrowsableState.Never)]
public enum PluginLogValueKind
{
    Null, String, Boolean, Char, SByte, Byte, Int16, UInt16, Int32, UInt32, Int64, UInt64, Single, Double
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record PluginLogField(string Key, PluginLogValueKind Kind, ulong Bits, string? Text)
{
    internal static PluginLogField Capture(string key, object? value) => value switch
    {
        null => new(key, PluginLogValueKind.Null, 0, null),
        bool v => new(key, PluginLogValueKind.Boolean, v ? 1UL : 0UL, null),
        char v => new(key, PluginLogValueKind.Char, v, null),
        sbyte v => new(key, PluginLogValueKind.SByte, unchecked((ulong)v), null),
        byte v => new(key, PluginLogValueKind.Byte, v, null),
        short v => new(key, PluginLogValueKind.Int16, unchecked((ulong)v), null),
        ushort v => new(key, PluginLogValueKind.UInt16, v, null),
        int v => new(key, PluginLogValueKind.Int32, unchecked((ulong)v), null),
        uint v => new(key, PluginLogValueKind.UInt32, v, null),
        long v => new(key, PluginLogValueKind.Int64, unchecked((ulong)v), null),
        ulong v => new(key, PluginLogValueKind.UInt64, v, null),
        float v => new(key, PluginLogValueKind.Single, BitConverter.SingleToUInt32Bits(v), null),
        double v => new(key, PluginLogValueKind.Double, BitConverter.DoubleToUInt64Bits(v), null),
        _ => new(key, PluginLogValueKind.String, 0, value.ToString())
    };

    internal object? Restore() => Kind switch
    {
        PluginLogValueKind.Null => null,
        PluginLogValueKind.String => Text,
        PluginLogValueKind.Boolean => Bits != 0,
        PluginLogValueKind.Char => (char)Bits,
        PluginLogValueKind.SByte => unchecked((sbyte)Bits),
        PluginLogValueKind.Byte => (byte)Bits,
        PluginLogValueKind.Int16 => unchecked((short)Bits),
        PluginLogValueKind.UInt16 => (ushort)Bits,
        PluginLogValueKind.Int32 => unchecked((int)Bits),
        PluginLogValueKind.UInt32 => (uint)Bits,
        PluginLogValueKind.Int64 => unchecked((long)Bits),
        PluginLogValueKind.UInt64 => Bits,
        PluginLogValueKind.Single => BitConverter.UInt32BitsToSingle((uint)Bits),
        PluginLogValueKind.Double => BitConverter.UInt64BitsToDouble(Bits),
        _ => throw new ArgumentException($"Unknown plugin log value kind '{Kind}'.")
    };
}

internal sealed class PluginLogContract(ILogger logger) : IPluginLog
{
    public bool IsEnabled(LogLevel level) => logger.IsEnabled(level);

    public void Log(PluginLogEvent entry)
    {
        var scopes = new Stack<IDisposable>();
        try
        {
            foreach (var scope in entry.Scopes)
            {
                object value = scope.Fields == null ? scope.Value.Restore() ?? ""
                    : new State(scope.Value.Text ?? "", scope.Fields);
                if (logger.BeginScope(value) is { } handle) scopes.Push(handle);
            }
            var ex = entry.Error is { } error ? new PluginLogException(error.TypeName, error.Message, error.StackTrace) : null;
            logger.Log(entry.Level, new EventId(entry.EventNumber, entry.EventName), new State(entry.Message, entry.Fields),
                ex, static (state, _) => state.ToString());
        }
        finally
        {
            ExceptionDispatchInfo? failure = null;
            while (scopes.TryPop(out var scope))
            {
                try { scope.Dispose(); }
                catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }
            }
            failure?.Throw();
        }
    }

    private sealed class State(string message, PluginLogField[] fields)
        : ReadOnlyCollection<KeyValuePair<string, object?>>(Array.ConvertAll(fields,
            f => new KeyValuePair<string, object?>(f.Key, f.Restore())))
    {
        public override string ToString() => message;
    }
}
