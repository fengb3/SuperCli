using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuperCli.Plugins;

internal sealed class PluginRequestException(string message) : Exception(message);

internal sealed record PluginRequest(string CatalogId, string[] Path, string[] Args, string OutputFormat)
{
    internal byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, PluginRequestJson.Default.PluginRequest);

    internal static PluginRequest Read(ReadOnlySpan<byte> bytes, string[] outputFormats)
    {
        PluginRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(bytes, PluginRequestJson.Default.PluginRequest);
        }
        catch (JsonException)
        {
            throw new PluginRequestException("Invalid plugin request JSON.");
        }

        if (request == null || string.IsNullOrWhiteSpace(request.CatalogId))
            throw new PluginRequestException("Plugin request requires a catalogId.");
        if (request.Path is not { Length: > 0 } || request.Path.Any(string.IsNullOrWhiteSpace))
            throw new PluginRequestException("Plugin request path must contain non-empty strings.");
        if (request.Args == null || request.Args.Any(a => a == null) ||
            !request.Args.AsSpan().StartsWith(request.Path))
            throw new PluginRequestException("Plugin request args must contain strings and start with the command path.");
        if (!outputFormats.Contains(request.OutputFormat, StringComparer.Ordinal))
            throw new PluginRequestException($"Invalid plugin request output format '{request.OutputFormat}'.");
        return request;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(PluginRequest))]
internal partial class PluginRequestJson : JsonSerializerContext;
