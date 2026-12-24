namespace SuperCli.Attributes;

/// <summary>Declares the canonical name and optional command-line aliases for a formatter.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OutputFormatAttribute(string format, params string[] aliases) : Attribute
{
    public string Format { get; } = format;
    public string[] Aliases { get; } = aliases;
}
