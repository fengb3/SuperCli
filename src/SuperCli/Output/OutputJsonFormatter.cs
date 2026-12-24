using System.Buffers;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace SuperCli;

/// <summary>Concrete JSON writer used by generated code. Each flush drains only the pending UTF-8 bytes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class OutputJsonFormatter : IOutputFormatter, IDisposable
{
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly Utf8JsonWriter _writer;
    private readonly bool _lines;
    private TextWriter _output = TextWriter.Null;

    public OutputJsonFormatter(bool lines)
    {
        _lines = lines;
        _writer = new Utf8JsonWriter(_buffer, new JsonWriterOptions { Indented = !lines });
    }

    public void BeginOutput(TextWriter writer) => _output = writer;

    public void BeginObject(string? name, string typeName)
    {
        if (name is null) _writer.WriteStartObject();
        else _writer.WriteStartObject(name);
    }

    public void EndObject() => _writer.WriteEndObject();

    public void BeginArray(string? name, ReadOnlySpan<string> columns)
    {
        if (name is null) _writer.WriteStartArray();
        else _writer.WriteStartArray(name);
    }

    public void EndArray() => _writer.WriteEndArray();

    public void WriteNull(string? name)
    {
        if (name is null) _writer.WriteNullValue();
        else _writer.WriteNull(name);
    }

    public void WriteString(string? name, string value)
    {
        if (name is null) _writer.WriteStringValue(value);
        else _writer.WriteString(name, value);
    }

    public void WriteBoolean(string? name, bool value)
    {
        if (name is null) _writer.WriteBooleanValue(value);
        else _writer.WriteBoolean(name, value);
    }

    public void WriteByte(string? name, byte value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteSByte(string? name, sbyte value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteInt16(string? name, short value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteUInt16(string? name, ushort value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteInt32(string? name, int value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteUInt32(string? name, uint value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteInt64(string? name, long value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteUInt64(string? name, ulong value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteSingle(string? name, float value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteDouble(string? name, double value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteDecimal(string? name, decimal value)
    {
        if (name is null) _writer.WriteNumberValue(value);
        else _writer.WriteNumber(name, value);
    }

    public void WriteDateTime(string? name, DateTime value)
    {
        if (name is null) _writer.WriteStringValue(value);
        else _writer.WriteString(name, value);
    }

    public void WriteRawJson(string? name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            WriteNull(name);
            return;
        }

        if (name != null) _writer.WritePropertyName(name);
        // Raw JSON can contain line breaks between tokens. Re-encode those tokens in JSONL.
        if (_lines) value.WriteTo(_writer);
        else _writer.WriteRawValue(value.GetRawText(), skipInputValidation: true);
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken) => DrainAsync(false, cancellationToken);
    public ValueTask EndOutputAsync(CancellationToken cancellationToken) => DrainAsync(true, cancellationToken);

    private async ValueTask DrainAsync(bool end, CancellationToken token)
    {
        _writer.Flush();
        if (_buffer.WrittenCount > 0)
        {
            string text = Encoding.UTF8.GetString(_buffer.WrittenSpan);
            _buffer.ResetWrittenCount();
            if (_lines) _writer.Reset(_buffer);
            if (_lines || end) await _output.WriteLineAsync(text.AsMemory(), token).ConfigureAwait(false);
            else await _output.WriteAsync(text.AsMemory(), token).ConfigureAwait(false);
        }
        await _output.FlushAsync(token).ConfigureAwait(false);
    }

    public void Dispose() => _writer.Dispose();
}
