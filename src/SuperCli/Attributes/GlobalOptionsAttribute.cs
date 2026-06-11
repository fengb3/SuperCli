namespace SuperCli.Attributes;

/// <summary>
/// Marks a class as a global options container. Properties decorated with <c>[Option]</c>
/// will be parsed from CLI arguments before command dispatch and injected via DI.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class GlobalOptionsAttribute : Attribute;
