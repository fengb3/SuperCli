namespace SuperCli.Attributes;

/// <summary>Restricts every command in this application to the listed output formats.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class EnabledOutputFormatsAttribute(params string[] formats) : Attribute
{
    public string[] Formats { get; } = formats;
}
