using System;

namespace SuperCli;

/// <summary>
/// Assembly-level attribute to set the CLI application description shown in root help text.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class CliDescriptionAttribute : Attribute
{
    public string Description { get; }
    public CliDescriptionAttribute(string description) => Description = description;
}
