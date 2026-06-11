namespace SuperCli.Attributes;

/// <summary>
/// Marks a command method parameter as a positional argument.
/// Positional arguments can be passed by position (without --name) or by name.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class ArgumentAttribute : Attribute
{
    /// <summary>
    /// Optional description for the argument, overriding XML doc comments.
    /// </summary>
    public string? Description { get; set; }
}
