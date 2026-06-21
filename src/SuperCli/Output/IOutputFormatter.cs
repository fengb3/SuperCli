namespace SuperCli;

/// <summary>
/// Source-generated, reflection-free output formatter. Serializes values to JSON or
/// Markdown (and any future built-in format) based on the active <c>--output</c> global option,
/// without any runtime reflection — fully compatible with Native AOT.
/// </summary>
/// <remarks>
/// <para>
/// The active format is read from <see cref="CommandExecuteContext.OutputFormat"/>, which the
/// framework sets while parsing the global <c>--output</c> option. The generated implementation
/// routes <see cref="Serialize{T}"/> through a closed switch over all <c>[Output]</c> types, so
/// every serialization call is statically resolvable and trimmer-safe.
/// </para>
/// <para>
/// Inject via constructor (preferred):
/// </para>
/// <code>
/// public ServerCommand(IOutputFormatter formatter) { ... }
/// </code>
/// <para>
/// Only types marked <c>[Output]</c> (and their <c>List&lt;T&gt;</c> / <c>T[]</c>) are serializable.
/// </para>
/// </remarks>
public interface IOutputFormatter
{
    /// <summary>
    /// The active output format, e.g. <c>"json"</c> or <c>"markdown"</c>, read from the
    /// current <see cref="CommandExecuteContext"/>.
    /// </summary>
    string Format { get; }

    /// <summary>
    /// Serializes <paramref name="value"/> to a string using the active format. The value's type
    /// <typeparamref name="T"/> must be marked <c>[Output]</c> (or be a collection of such a type).
    /// </summary>
    /// <typeparam name="T">The output type, marked <c>[Output]</c>.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <returns>The formatted string (e.g. JSON text or a Markdown document).</returns>
    string Serialize<T>(T value);
}
