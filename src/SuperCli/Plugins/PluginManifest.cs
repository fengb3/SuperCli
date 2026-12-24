using System.Runtime.InteropServices;
using System.Text.Json;
using SuperCli.Exceptions;

namespace SuperCli.Plugins;

public sealed record PluginGroup(string[] Path, string Summary);
public sealed record PluginCommand(string[] Path, string Summary, string Example, PluginParameter[] Parameters);
public sealed record PluginParameter(string Name, string Kind, string Type, bool Required, bool IsFlag,
    string? ShortName, string? Default, string Description);

public sealed record PluginImport(string ContractId, string Fingerprint);
public sealed record PluginExport(string ContractId, string Fingerprint, string ExportId, string? Key, string? Name,
    string Lifetime);

internal sealed record PluginManifest(int SchemaVersion, int AbiVersion, string Id, string Rid, string Library,
    string CatalogId, PluginGroup[] Groups, PluginCommand[] Commands, PluginImport[] Imports, PluginExport[] Exports)
{
    // v2 catalogs published before configurable formats always accepted both.
    internal static string[] LegacyOutputFormats => ["json", "markdown"];
    public string[] OutputFormats { get; init; } = LegacyOutputFormats;

    internal static PluginManifest Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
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
        new Reader(source).ReadPublishCatalog(catalog, targetRid, library);

    private sealed class Reader(string source)
    {
        internal PluginManifest ReadManifest(JsonElement value)
        {
            CheckVersions(value);
            var rid = ReadRequiredString(value, "rid");
            var library = ReadRequiredString(value, "library");

            if (!string.Equals(rid, RuntimeInformation.RuntimeIdentifier, StringComparison.Ordinal))
                throw Invalid($"RID '{rid}' does not match the current RID '{RuntimeInformation.RuntimeIdentifier}'.");

            return ReadCatalog(value, rid, library, groupsOptional: true);
        }

        internal PluginManifest ReadPublishCatalog(JsonElement value, string rid, string library)
        {
            CheckVersions(value);
            return ReadCatalog(value, rid, library, groupsOptional: false);
        }

        private PluginManifest ReadCatalog(JsonElement value, string rid, string library, bool groupsOptional)
        {
            var id = ReadRequiredString(value, "id");
            var catalogId = ReadDigest(value, "catalogId");

            if (library is "." or ".." || library.AsSpan().IndexOfAny('/', '\\', ':') >= 0 ||
                library.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw Invalid($"'library' must be a file name in the manifest directory. Found '{library}'.");
            }

            var imports = ReadArray(value, "imports", item =>
                new PluginImport(ReadRequiredString(item, "contractId"), ReadDigest(item, "fingerprint")));
            var exports = ReadArray(value, "exports", ReadExport);
            if (imports.DistinctBy(i => i.ContractId).Count() != imports.Length ||
                exports.DistinctBy(e => e.ExportId).Count() != exports.Length ||
                exports.DistinctBy(e => (e.ContractId, e.Key, e.Name)).Count() != exports.Length ||
                exports.GroupBy(e => (e.ContractId, e.Key)).Any(g => g.Count() > 1 && g.Any(e => e.Name == null)))
                throw Invalid("Duplicate or ambiguous service declaration.");

            var formats = ReadProperty(value, "outputFormats").ValueKind == JsonValueKind.Undefined
                ? LegacyOutputFormats
                : ReadArray(value, "outputFormats", item => NonEmptyString(item, "outputFormats"));
            if (formats.Length == 0 || formats.Distinct(StringComparer.Ordinal).Count() != formats.Length ||
                formats.Any(f => f[0] == '-' || f.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
                throw Invalid("'outputFormats' must contain distinct, valid format names.");

            return new PluginManifest(2, 2, id, rid, library, catalogId,
                ReadArray(value, "groups", ReadGroup, optional: groupsOptional),
                ReadArray(value, "commands", ReadCommand), imports, exports) { OutputFormats = formats };
        }

        private PluginExport ReadExport(JsonElement item)
        {
            var lifetime = ReadRequiredString(item, "lifetime");
            if (lifetime is not ("singleton" or "scoped" or "transient"))
                throw Invalid($"Unknown service export lifetime '{lifetime}'.");
            return new(ReadRequiredString(item, "contractId"), ReadDigest(item, "fingerprint"), ReadDigest(item, "exportId"),
                OptionalIdentity("key"), OptionalIdentity("name"), lifetime);

            string? OptionalIdentity(string field)
            {
                var property = ReadProperty(item, field);
                if (property.ValueKind == JsonValueKind.Null) return null;
                if (property.ValueKind != JsonValueKind.String || property.GetString() is not { Length: > 0 } text)
                    throw Invalid($"'{field}' must be null or a non-empty string.");
                return text;
            }
        }

        private string ReadDigest(JsonElement item, string field)
        {
            var digest = ReadRequiredString(item, field);
            if (digest.Length != 64 || !digest.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
                throw Invalid($"'{field}' must be a lowercase SHA-256 digest.");
            return digest;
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

        private void CheckVersions(JsonElement value)
        {
            var schema = ReadProperty(value, "schemaVersion");
            var abi = ReadProperty(value, "abiVersion");
            static bool Supported(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n == 2;
            static string Display(JsonElement v) => v.ValueKind == JsonValueKind.Undefined ? "(missing)" : v.GetRawText();
            if (!Supported(schema) || !Supported(abi))
                throw Invalid($"Unsupported schemaVersion={Display(schema)}, abiVersion={Display(abi)}. Expected schemaVersion=2, abiVersion=2. " +
                    "Republish the host and plugin with matching SuperCli and SuperCli.PluginSdk packages.");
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
