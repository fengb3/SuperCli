namespace SuperCli.Attributes;

/// <summary>
/// Marks a property on a <c>[GlobalOptions]</c> class as a CLI global option.
/// </summary>
/// <example>
/// <code>
/// [Option("--verbose", ShortName = "-v")]
/// public bool Verbose { get; set; }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property)]
public sealed class OptionAttribute : Attribute
{
    /// <summary>
    /// The long-form CLI option name (e.g. <c>"--verbose"</c>, <c>"--config"</c>).
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Optional short-form CLI option name (e.g. <c>"-v"</c>).
    /// </summary>
    public string? ShortName { get; set; }

    public OptionAttribute(string name)
    {
        Name = name;
    }
}
