namespace SuperCli.Attributes;

/// <summary>Selects the output format used when the caller omits --output. Defaults to JSON.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DefaultOutputFormatAttribute(string format) : Attribute
{
    public string Format { get; } = format;
}
