using System.Text;
using System.Text.Json;
using SuperCli;

namespace OutputProbe;

// Compile-time contract only. Every generated call site uses a sealed formatter.
internal interface IFieldFormatter
{
    void WriteString(string name, string value);
    void WriteInt32(string name, int value);
    void WriteInt64(string name, long value);
    void WriteBoolean(string name, bool value);
}

internal sealed class JsonFormatter(Utf8JsonWriter writer) : IFieldFormatter
{
    public void BeginObject() => writer.WriteStartObject();
    public void EndObject() => writer.WriteEndObject();
    public void BeginArray() => writer.WriteStartArray();
    public void EndArray() => writer.WriteEndArray();
    public void WriteString(string name, string value) => writer.WriteString(name, value);
    public void WriteInt32(string name, int value) => writer.WriteNumber(name, value);
    public void WriteInt64(string name, long value) => writer.WriteNumber(name, value);
    public void WriteBoolean(string name, bool value) => writer.WriteBoolean(name, value);
}

#if !JSON_ONLY
internal sealed class MarkdownFormatter(bool single) : IFieldFormatter
{
    private readonly StringBuilder builder = new();

    public void Heading(string title) => builder.AppendLine(title).AppendLine();
    public void Header(string columns, string separator) => builder.AppendLine(columns).AppendLine(separator);
    public void BeginRow() => builder.Append('|');
    public void EndRow() => builder.AppendLine();
    public override string ToString() => builder.ToString();

    public void WriteInt32(string name, int value) => WriteString(name, value.ToString());
    public void WriteInt64(string name, long value) => WriteString(name, value.ToString());
    public void WriteBoolean(string name, bool value) => WriteString(name, value.ToString());

    public void WriteString(string name, string value)
    {
        if (single)
            builder.AppendLine($"- **{name}**: {value}");
        else
            builder.Append(' ').Append(value.Replace("|", "\\|").Replace("\n", " ")).Append(" |");
    }
}
#endif

internal sealed partial class Renderer
{
#if JSON_ONLY
    public Renderer(string format) { }
    public string Serialize(object value) => SerializeJson(value);
#else
    private readonly CommandExecuteContext context;
    public Renderer(string format) => context = new CommandExecuteContext { OutputFormat = format };

    public string Serialize(object value) => context.OutputFormat switch
    {
        "json" => SerializeJson(value),
        "markdown" => SerializeMarkdown(value),
        _ => throw new ArgumentException(context.OutputFormat)
    };
#endif
}
