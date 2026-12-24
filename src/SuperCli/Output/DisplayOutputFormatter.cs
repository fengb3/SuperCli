using System.ComponentModel;
using System.Text;

namespace SuperCli;

/// <summary>Concrete Markdown and plain text output for the generated command writers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DisplayOutputFormatter(bool markdown) : OutputFormatterBase
{
    private sealed class Sequence(string[] columns)
    {
        public string[] Columns { get; } = columns;
        public bool HasItems { get; set; }
    }

    private readonly Stack<Sequence> _sequences = new();
    private readonly StringBuilder _row = new();

    private void BeginRow(Sequence sequence)
    {
        if (!sequence.HasItems)
        {
            _row.Append("| ").AppendJoin(" | ", sequence.Columns).AppendLine(" |");
            _row.Append('|');
            foreach (var _ in sequence.Columns) _row.Append(" --- |");
            _row.AppendLine();
            sequence.HasItems = true;
        }
        _row.Append('|');
    }

    public override void BeginObject(string? name, string typeName)
    {
        if (_sequences.TryPeek(out var sequence))
        {
            if (sequence.Columns.Length != 0)
            {
                BeginRow(sequence);
                return;
            }
            sequence.HasItems = true;
        }
        if (markdown)
        {
            Writer.WriteLine($"## {typeName}");
            Writer.WriteLine();
        }
        else if (name != null) Writer.WriteLine($"{name}:");
    }

    public override void EndObject()
    {
        if (_row.Length == 0) return;
        Writer.WriteLine(_row.ToString());
        _row.Clear();
    }

    public override void BeginArray(string? name, ReadOnlySpan<string> columns)
    {
        if (_sequences.TryPeek(out var parent)) parent.HasItems = true;
        if (name != null && columns.IsEmpty)
            Writer.WriteLine(markdown ? $"- **{name}**:" : $"{name}:");
        _sequences.Push(new Sequence(markdown ? columns.ToArray() : []));
    }

    public override void EndArray()
    {
        if (!_sequences.Pop().HasItems && markdown) Writer.WriteLine("_No items._");
    }

    public override void WriteNull(string? name)
    {
        if (name == null && _sequences.TryPeek(out var sequence) && sequence.Columns.Length > 0)
        {
            BeginRow(sequence);
            foreach (var _ in sequence.Columns) _row.Append(" (none) |");
            EndObject();
            return;
        }
        WriteString(name, markdown ? "(none)" : "");
    }

    public override void WriteString(string? name, string value)
    {
        if (_row.Length != 0)
        {
            _row.Append(' ').Append(Escape(value)).Append(" |");
            return;
        }
        if (name != null)
        {
            Writer.WriteLine(markdown ? $"- **{name}**: {value}" : $"{name}: {value}");
            return;
        }
        if (_sequences.TryPeek(out var sequence))
        {
            sequence.HasItems = true;
            if (markdown)
            {
                Writer.WriteLine($"  - {Escape(value)}");
                return;
            }
        }
        Writer.WriteLine(value);
    }

    private static string Escape(string value) =>
        value.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
}
