namespace SuperCli.Attributes;

/// <summary>
/// Marks a class or struct as a serializable CLI output type. The source generator
/// collects all <c>[Output]</c> types and generates reflection-free serializers
/// (JSON via a concrete formatter over <c>Utf8JsonWriter</c>, plus Markdown renderers)
/// so commands can produce structured output under Native AOT.
/// </summary>
/// <remarks>
/// <para>
/// Mark a DTO and pass an instance (or a collection of instances) to
/// <see cref="SuperCli.IOutputFormatter.Serialize{T}"/>:
/// </para>
/// <code>
/// [Output]
/// public class ServerInfo { public string Name { get; set; } }
/// </code>
/// <para>
/// Nested reference-type properties must also be marked <c>[Output]</c> — the generator
/// does not reflect over arbitrary unmarked types (that would break Native AOT trimming).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class OutputAttribute : Attribute;
