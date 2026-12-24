using System.Globalization;
using System.Text.Json;

namespace SuperCli;

/// <summary>Manual output in the current command scope. Prefer returning a result from a command.</summary>
public interface IOutput
{
    string Format { get; }
    ValueTask WriteAsync<T>(T value);
}

/// <summary>Owns the entire result, including enumeration when T is an async stream.</summary>
public interface IOutputFormatter<T>
{
    ValueTask WriteAsync(T value, TextWriter writer, CancellationToken cancellationToken);
}

/// <summary>
/// The generator calls these operations on the concrete type. A null name denotes a root
/// or a sequence element. The supplied writer is owned by the caller.
/// </summary>
public interface IOutputFormatter
{
    void BeginOutput(TextWriter writer);
    void BeginObject(string? name, string typeName);
    void EndObject();
    void BeginArray(string? name, ReadOnlySpan<string> columns);
    void EndArray();
    void WriteNull(string? name);
    void WriteString(string? name, string value);
    void WriteBoolean(string? name, bool value);
    void WriteByte(string? name, byte value);
    void WriteSByte(string? name, sbyte value);
    void WriteInt16(string? name, short value);
    void WriteUInt16(string? name, ushort value);
    void WriteInt32(string? name, int value);
    void WriteUInt32(string? name, uint value);
    void WriteInt64(string? name, long value);
    void WriteUInt64(string? name, ulong value);
    void WriteSingle(string? name, float value);
    void WriteDouble(string? name, double value);
    void WriteDecimal(string? name, decimal value);
    void WriteDateTime(string? name, DateTime value);
    void WriteRawJson(string? name, JsonElement value);
    ValueTask FlushAsync(CancellationToken cancellationToken);
    ValueTask EndOutputAsync(CancellationToken cancellationToken);
}

/// <summary>Text-oriented defaults for custom formats. Override structure and scalar methods as needed.</summary>
public abstract class OutputFormatterBase : IOutputFormatter
{
    protected TextWriter Writer { get; private set; } = TextWriter.Null;

    public virtual void BeginOutput(TextWriter writer) => Writer = writer;
    public virtual void BeginObject(string? name, string typeName) { }
    public virtual void EndObject() { }
    public virtual void BeginArray(string? name, ReadOnlySpan<string> columns) { }
    public virtual void EndArray() { }
    public virtual void WriteNull(string? name) => WriteString(name, "");
    public abstract void WriteString(string? name, string value);
    public virtual void WriteBoolean(string? name, bool value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteByte(string? name, byte value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteSByte(string? name, sbyte value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteInt16(string? name, short value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteUInt16(string? name, ushort value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteInt32(string? name, int value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteUInt32(string? name, uint value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteInt64(string? name, long value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteUInt64(string? name, ulong value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteSingle(string? name, float value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteDouble(string? name, double value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteDecimal(string? name, decimal value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteDateTime(string? name, DateTime value) => WriteString(name, value.ToString(CultureInfo.InvariantCulture));
    public virtual void WriteRawJson(string? name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) WriteNull(name);
        else WriteString(name, value.GetRawText());
    }

    public virtual ValueTask FlushAsync(CancellationToken cancellationToken) => new(Writer.FlushAsync(cancellationToken));
    public virtual ValueTask EndOutputAsync(CancellationToken cancellationToken) => FlushAsync(cancellationToken);
}
