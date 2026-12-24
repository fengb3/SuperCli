using System.Text;
using System.Text.Json;

namespace OutputProbe;

internal readonly record struct Field(string Name, string JsonName);

internal interface IShape<T>
{
    string Name { get; }
    ReadOnlySpan<Field> Fields { get; }
    void Visit(T item, IVisitor visitor);
}

internal interface IVisitor
{
    void Write(Field field, string value);
    void Write(Field field, int value);
    void Write(Field field, long value);
    void Write(Field field, bool value);
}

internal sealed class JsonVisitor(Utf8JsonWriter writer) : IVisitor
{
    public void Write(Field field, string value) => writer.WriteString(field.JsonName, value);
    public void Write(Field field, int value) => writer.WriteNumber(field.JsonName, value);
    public void Write(Field field, long value) => writer.WriteNumber(field.JsonName, value);
    public void Write(Field field, bool value) => writer.WriteBoolean(field.JsonName, value);
}

#if !JSON_ONLY
internal sealed class MarkdownVisitor(StringBuilder builder, bool single) : IVisitor
{
    public void Write(Field field, int value) => Write(field, value.ToString());
    public void Write(Field field, long value) => Write(field, value.ToString());
    public void Write(Field field, bool value) => Write(field, value.ToString());

    public void Write(Field field, string value)
    {
        if (single)
            builder.AppendLine($"- **{field.Name}**: {value}");
        else
            builder.Append(' ').Append(value.Replace("|", "\\|").Replace("\n", " ")).Append(" |");
    }
}
#endif

internal sealed partial class Renderer
{
    private string Render<T>(IShape<T> shape, ReadOnlySpan<T> rows, bool single)
    {
#if !JSON_ONLY
        switch (context.OutputFormat)
        {
            case "json": break;
            case "markdown": return Markdown(shape, rows, single);
            default: throw new ArgumentException(context.OutputFormat);
        }
#endif
        // Match the existing formatter's indentation, buffering and final string copy.
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true });
        var visitor = new JsonVisitor(writer);
        if (!single) writer.WriteStartArray();
        foreach (var row in rows)
        {
            writer.WriteStartObject();
            shape.Visit(row, visitor);
            writer.WriteEndObject();
        }
        if (!single) writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(ms.ToArray());
    }

#if !JSON_ONLY
    private static string Markdown<T>(IShape<T> shape, ReadOnlySpan<T> rows, bool single)
    {
        if (rows.IsEmpty) return "_No items._\n";
        var builder = new StringBuilder();
        var visitor = new MarkdownVisitor(builder, single);
        if (single)
        {
            builder.AppendLine($"## {shape.Name}").AppendLine();
            shape.Visit(rows[0], visitor);
        }
        else
        {
            builder.Append('|');
            foreach (var field in shape.Fields) builder.Append(' ').Append(field.Name).Append(" |");
            builder.AppendLine().Append('|');
            foreach (var _ in shape.Fields) builder.Append(" --- |");
            builder.AppendLine();
            foreach (var item in rows)
            {
                builder.Append('|');
                shape.Visit(item, visitor);
                builder.AppendLine();
            }
        }
        return builder.ToString();
    }
#endif
}
