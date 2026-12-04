using System.Runtime.InteropServices;
using System.Text.Json;
using SuperCli.Exceptions;

namespace SuperCli.Plugins;

public sealed record PluginGroup(string[] Path, string Summary);
public sealed record PluginCommand(string[] Path, string Summary, string Example, PluginParameter[] Parameters);
public sealed record PluginParameter(string Name, string Kind, string Type, bool Required, bool IsFlag,
    string? ShortName, string? Default, string Description);

internal sealed record PluginManifest(int SchemaVersion, int AbiVersion, string Id, string Rid, string Library,
    string CatalogId, PluginGroup[] Groups, PluginCommand[] Commands)
{
    internal static PluginManifest Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            return new Reader(path).ReadManifest(document.RootElement);
        }
        catch (FileNotFoundException exception)
        {
            throw new PluginConfigurationException($"Plugin manifest '{path}' does not exist.", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginConfigurationException($"Could not read plugin manifest '{path}'.", exception);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new PluginConfigurationException($"Plugin manifest '{path}' contains invalid JSON.", exception);
        }
    }

    internal static void ValidateCatalog(JsonElement catalog, string source, string targetRid, string library) =>
        new Reader(source).ReadCatalog(catalog, targetRid, library, groupsOptional: false);

    private sealed class Reader(string source)
    {
        internal PluginManifest ReadManifest(JsonElement value)
        {
            var rid = ReadRequiredString(value, "rid");
            var library = ReadRequiredString(value, "library");

            if (!string.Equals(rid, RuntimeInformation.RuntimeIdentifier, StringComparison.Ordinal))
                throw Invalid($"RID '{rid}' does not match the current RID '{RuntimeInformation.RuntimeIdentifier}'.");

            return ReadCatalog(value, rid, library, groupsOptional: true);
        }

        internal PluginManifest ReadCatalog(JsonElement value, string rid, string library, bool groupsOptional)
        {
            var schemaVersion = ReadVersion(value, "schemaVersion");
            var abiVersion = ReadVersion(value, "abiVersion");
            var id = ReadRequiredString(value, "id");
            var catalogId = ReadRequiredString(value, "catalogId");

            if (library is "." or ".." || library.AsSpan().IndexOfAny('/', '\\', ':') >= 0 ||
                library.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw Invalid($"'library' must be a file name in the manifest directory. Found '{library}'.");
            }

            return new PluginManifest(schemaVersion, abiVersion, id, rid, library, catalogId,
                ReadArray(value, "groups", ReadGroup, optional: groupsOptional),
                ReadArray(value, "commands", ReadCommand));
        }

        private PluginGroup ReadGroup(JsonElement value) =>
            new(ReadPath(value), ReadOptionalString(value, "summary") ?? "");

        private PluginCommand ReadCommand(JsonElement value) =>
            new(ReadPath(value), ReadOptionalString(value, "summary") ?? "",
                ReadOptionalString(value, "example") ?? "",
                ReadArray(value, "parameters", ReadParameter, optional: true));

        private PluginParameter ReadParameter(JsonElement value)
        {
            var name = ReadRequiredString(value, "name");
            var kind = ReadRequiredString(value, "kind");
            if (kind is not ("argument" or "option"))
                throw Invalid($"Unknown parameter kind '{kind}' for '{name}'.");

            return new PluginParameter(name, kind, ReadRequiredString(value, "type"),
                ReadBoolean(value, "required"), ReadBoolean(value, "isFlag", optional: true),
                ReadOptionalString(value, "shortName"), ReadOptionalString(value, "default"),
                ReadOptionalString(value, "description") ?? "");
        }

        private string[] ReadPath(JsonElement value)
        {
            var path = ReadArray(value, "path", segment => NonEmptyString(segment, "path segment"));
            if (path.Length == 0)
                throw Invalid("'path' must contain at least one segment.");

            return path;
        }

        private T[] ReadArray<T>(JsonElement value, string field, Func<JsonElement, T> read, bool optional = false)
        {
            var property = ReadProperty(value, field);
            if (optional && property.ValueKind == JsonValueKind.Undefined)
                return [];
            if (property.ValueKind != JsonValueKind.Array)
                throw Invalid($"'{field}' must be an array.");

            return property.EnumerateArray().Select(read).ToArray();
        }

        private int ReadVersion(JsonElement value, string field)
        {
            var property = ReadProperty(value, field);
            if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var version))
                throw Invalid($"'{field}' must be an integer.");
            if (version != 1)
                throw Invalid($"Unsupported '{field}' value '{property.GetRawText()}'. Expected 1.");

            return version;
        }

        private bool ReadBoolean(JsonElement value, string field, bool optional = false)
        {
            var property = ReadProperty(value, field);
            if (optional && property.ValueKind == JsonValueKind.Undefined)
                return false;
            if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid($"'{field}' must be a boolean.");

            return property.GetBoolean();
        }

        private string ReadRequiredString(JsonElement value, string field) =>
            NonEmptyString(ReadProperty(value, field), field);

        private string NonEmptyString(JsonElement value, string field)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(text))
                throw Invalid($"'{field}' must be a non-empty string.");

            return text;
        }

        private string? ReadOptionalString(JsonElement value, string field)
        {
            var property = ReadProperty(value, field);
            return property.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                JsonValueKind.String => property.GetString(),
                _ => throw Invalid($"'{field}' must be a string.")
            };
        }

        private JsonElement ReadProperty(JsonElement value, string field)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Invalid($"Expected an object containing '{field}'.");

            return value.TryGetProperty(field, out var property) ? property : default;
        }

        private PluginConfigurationException Invalid(string reason) =>
            new($"Invalid plugin manifest '{source}'. {reason}");
    }
}
